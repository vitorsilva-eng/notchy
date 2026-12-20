using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.Google;

internal sealed record CalEvent(string Id, string Title, DateTime Start, DateTime End, bool AllDay, string? JoinUrl, string? Link);

/// <summary>
/// Google Calendar on the island (read-only scope, primary calendar). Pill: the next meeting,
/// "14:30 Standup", "em 12 min · Standup" in the last hour, "Agora · Standup" while it runs.
/// Detail page: the next 24 hours, with "Entrar" for Meet/Teams/Zoom links. A reminder 5 minutes
/// before each meeting; clicking it opens the call. The 24-hour window is re-read every 5 minutes
/// (one small request with a field mask); a timer runs only while a meeting is less than an hour away.
/// </summary>
internal sealed partial class CalendarModule : INotchyModule
{
    internal const string ModuleKey = "calendar";
    internal const string WidgetId = "dev.notchy.hub." + ModuleKey;
    private const string Api = "https://www.googleapis.com/calendar/v3/calendars/primary/events";
    private static readonly TimeSpan RemindBefore = TimeSpan.FromMinutes(5);
    private const int MaxRows = 6;

    private readonly NotchyContext _ctx;
    private readonly GoogleAuth _auth;
    private readonly HashSet<string> _reminded = new(StringComparer.Ordinal);
    private readonly Timer _tick;
    private volatile CalEvent[] _events = [];
    private DateTime? _lastOkUtc;
    private string? _errorText;   // set when Google answered 403 (API off in the Cloud project)
    private bool _error, _loaded;
    private volatile bool _disposed;
    private string _pillLabel = "";

    public CalendarModule(NotchyContext ctx)
    {
        _ctx = ctx;
        _auth = GoogleAuth.For(ctx);
        _auth.Changed += OnAuthChanged;
        _tick = new Timer(_ => OnTick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public string Key => ModuleKey;
    public TimeSpan PollInterval => TimeSpan.FromMinutes(5);
    public bool IsConfigured => _auth.SignedIn;

    public IAutoWidthWidget CreateWidget() => new Widget(this);

    private void OnAuthChanged()
    {
        if (_disposed) return;
        if (_auth.SignedIn) _ctx.Scheduler.RunSoon(ModuleKey);
        else { _events = []; _loaded = false; Rearm(); }
        Changed();
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (!_auth.SignedIn) return;
        try
        {
            var now = DateTime.UtcNow;
            string url = Api + "?singleEvents=true&orderBy=startTime&maxResults=25"
                + "&timeMin=" + Uri.EscapeDataString(now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))
                + "&timeMax=" + Uri.EscapeDataString(now.AddHours(24).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))
                + "&fields=" + Uri.EscapeDataString("items(id,summary,status,start,end,hangoutLink,htmlLink,location,description,conferenceData/entryPoints(entryPointType,uri),attendees(self,responseStatus))");
            using var doc = await _auth.GetJsonAsync(url, ct).ConfigureAwait(false);
            if (doc == null) return;
            _events = Parse(doc.RootElement);
            _lastOkUtc = DateTime.UtcNow;
            _error = false;
            _errorText = null;
            _loaded = true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _error = true;
            _errorText = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden }
                ? "A Google Calendar API está desativada no projeto do Google Cloud."
                : null;
            throw;
        }
        finally
        {
            Rearm();
            Changed();
        }
    }

    internal static CalEvent[] Parse(JsonElement root)
    {
        var list = new List<CalEvent>();
        if (!root.TryGetProperty("items", out var items)) return [];
        foreach (var e in items.EnumerateArray())
        {
            if (Str(e, "status") == "cancelled") continue;
            if (e.TryGetProperty("attendees", out var att) && att.EnumerateArray().Any(a =>
                    a.TryGetProperty("self", out var s) && s.ValueKind == JsonValueKind.True && Str(a, "responseStatus") == "declined"))
                continue;
            if (!e.TryGetProperty("start", out var st) || !e.TryGetProperty("end", out var en)) continue;
            bool allDay = Str(st, "dateTime") == null;
            DateTime start, end;
            if (allDay)
            {
                if (!DateTime.TryParseExact(Str(st, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start)) continue;
                if (!DateTime.TryParseExact(Str(en, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end)) end = start.AddDays(1);
            }
            else
            {
                if (!DateTimeOffset.TryParse(Str(st, "dateTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var s0)) continue;
                start = s0.LocalDateTime;
                end = DateTimeOffset.TryParse(Str(en, "dateTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var e0) ? e0.LocalDateTime : start.AddHours(1);
            }
            list.Add(new CalEvent(Str(e, "id") ?? "", Str(e, "summary") is { Length: > 0 } t ? t : "(sem título)", start, end, allDay, JoinUrl(e), Str(e, "htmlLink")));
        }
        return list.OrderBy(x => x.AllDay ? 0 : 1).ThenBy(x => x.Start).ToArray();
    }

    /// <summary>Meet link, then a video entry point, then a Teams/Zoom/Meet URL in the location or description.</summary>
    private static string? JoinUrl(JsonElement e)
    {
        if (Str(e, "hangoutLink") is { } meet) return meet;
        if (e.TryGetProperty("conferenceData", out var cd) && cd.TryGetProperty("entryPoints", out var eps))
            foreach (var ep in eps.EnumerateArray())
                if (Str(ep, "entryPointType") == "video" && Str(ep, "uri") is { } uri && uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return uri;
        foreach (var field in new[] { "location", "description" })
            if (Str(e, field) is { } text && MeetingLink().Match(text) is { Success: true } m)
                return m.Value;
        return null;
    }

    [GeneratedRegex(@"https://(teams\.microsoft\.com/l/meetup-join|teams\.live\.com/meet|[\w.-]*zoom\.us/[jw]/|meet\.google\.com/)[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingLink();

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---- next meeting, pill text, reminders ----

    private CalEvent? Next(DateTime now) => _events.FirstOrDefault(e => !e.AllDay && e.End > now);

    private string PillLabel()
    {
        if (!_auth.SignedIn) return "";
        var now = DateTime.Now;
        var next = Next(now);
        if (next == null || next.Start > now.AddHours(12)) return "";
        string title = Shorten(next.Title, 22);
        if (next.Start <= now) return "Agora · " + title;
        var mins = (int)Math.Ceiling((next.Start - now).TotalMinutes);
        return mins <= 60 ? $"em {mins} min · {title}" : next.Start.ToString("HH:mm", CultureInfo.InvariantCulture) + " " + title;
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

    /// <summary>Runs every 30 s while a meeting is under an hour away; otherwise once, an hour before the next one.</summary>
    private void Rearm()
    {
        if (_disposed) return;
        var now = DateTime.Now;
        var next = Next(now);
        TimeSpan due;
        if (next == null || !_auth.SignedIn) due = Timeout.InfiniteTimeSpan;
        else if (next.Start - now <= TimeSpan.FromHours(1)) due = TimeSpan.FromSeconds(30);
        else due = next.Start - now - TimeSpan.FromHours(1);
        try { _tick.Change(due, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
        CheckReminders(now);
    }

    private void OnTick()
    {
        if (_disposed) return;
        Changed();
        Rearm();
    }

    private void CheckReminders(DateTime now)
    {
        foreach (var e in _events)
        {
            if (e.AllDay || e.Start <= now || e.Start - now > RemindBefore) continue;
            string key = e.Id + "|" + e.Start.ToString("o", CultureInfo.InvariantCulture);
            lock (_reminded) if (!_reminded.Add(key)) continue;
            int mins = Math.Max(1, (int)Math.Ceiling((e.Start - now).TotalMinutes));
            string? target = e.JoinUrl ?? e.Link;
            _ctx.Host.PostReminder(new ReminderData
            {
                Title = $"Reunião em {mins} min",
                Body = e.Title + (e.JoinUrl != null ? " · clique para entrar" : ""),
                Source = "Agenda",
                Duration = TimeSpan.FromSeconds(12),
                OnClick = target == null ? null : () => GoogleUi.Open(target),
            });
            HubLog.Info($"[calendar] reminder posted ({mins} min before)");
        }
        lock (_reminded) if (_reminded.Count > 200) _reminded.Clear();
    }

    private void Changed()
    {
        if (_disposed) return;
        string label = PillLabel();
        if (label != Volatile.Read(ref _pillLabel))
        {
            Volatile.Write(ref _pillLabel, label);
            _ctx.Host.InvalidateWidgetLayout();
        }
        _ctx.Host.InvalidateDetailPageSize();
        _ctx.Host.RequestRedraw();
    }

    private string StatusText()
    {
        if (_error) return _errorText ?? "Sem conexão · tentando de novo";
        if (_lastOkUtc is { } t) return "Atualizado " + t.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        return "Carregando…";
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _auth.Changed -= OnAuthChanged;
        _tick.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---- collapsed pill ----

    private sealed class Widget(CalendarModule m) : IAutoWidthWidget
    {
        private const float TextSize = 12.5f, IconW = 13f;
        private IPluginHost? _host;

        public string Id => WidgetId;
        public string DisplayName => "Agenda";
        public IDetailPage? DetailPage { get; } = new Detail(m);
        public bool WidthVaries => true;

        public Box? Layout(float availableHeight)
        {
            string label = m.PillLabel();
            Volatile.Write(ref m._pillLabel, label);
            return label.Length == 0
                ? WidgetKit.Row(WidgetKit.Icon(IconW))
                : WidgetKit.Row(WidgetKit.Icon(IconW), WidgetKit.Gap(6f), WidgetKit.Text(label, TextSize, TextWeight.SemiBold));
        }

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            var c = WidgetKit.ContentRect(rect);
            float cy = c.MidY + frame.TextOffsetY, x = c.Left;
            var fg = frame.Theme.TextColor.WithAlpha(frame.Alpha);
            using (var p = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, Color = fg, StrokeCap = SKStrokeCap.Round })
            {
                var body = new SKRect(x + 0.5f, cy - 5f, x + 12.5f, cy + 6f);
                canvas.DrawRoundRect(body, 2f, 2f, p);
                canvas.DrawLine(body.Left, cy - 1.5f, body.Right, cy - 1.5f, p);
                canvas.DrawLine(x + 4f, cy - 7f, x + 4f, cy - 4f, p);
                canvas.DrawLine(x + 9f, cy - 7f, x + 9f, cy - 4f, p);
            }
            string label = m.PillLabel();
            if (label.Length > 0)
            {
                bool soon = label.StartsWith("em ", StringComparison.Ordinal) || label.StartsWith("Agora", StringComparison.Ordinal);
                using var text = new SKPaint
                {
                    IsAntialias = true, TextSize = TextSize, Typeface = WidgetKit.Typeface(TextWeight.SemiBold),
                    Color = (soon ? Ui.Warn : frame.Theme.TextColor).WithAlpha(frame.Alpha),
                };
                canvas.DrawText(label, x + IconW + 6f, cy + 4.5f, text);
            }
        }

        public WidgetHit HitTest(float x, float y, SKRect rect)
            => x >= 0 && x <= rect.Width && y >= 0 && y <= rect.Height ? new WidgetHit("detail") : WidgetHit.None;

        public void OnLeftClick(string? action, float x, float y)
        {
            if (action == "detail") _host?.ToggleDetailPage(WidgetId);
        }

        public void OnRightClick() { }
        public void OnActivate(IPluginHost host) => _host = host;
        public void OnDeactivate() => _host = null;
    }

    // ---- expanded page ----

    private sealed class Detail(CalendarModule m) : IDetailPage
    {
        private const float LayoutW = 380f, PadX = 14f, Top = 42f, RowH = 40f, Gap = 4f, FootH = 24f;
        private static readonly SKRect AccountBtn = new(LayoutW - PadX - 70, 12, LayoutW - PadX, 34);
        private CalEvent[] _shown = [];

        public float MeasureWidth() => LayoutW;
        public float MeasureHeight() => LayoutH();

        private int Rows() => Math.Clamp(m._auth.SignedIn ? m._events.Length : 1, 1, MaxRows);
        private float LayoutH() => Top + Rows() * (RowH + Gap) + FootH;
        private float Scale(SKRect rect) => Math.Min(Math.Min(rect.Width / LayoutW, rect.Height / LayoutH()), 1f);
        private static SKRect RowRect(int i) => new(PadX, Top + i * (RowH + Gap), LayoutW - PadX, Top + i * (RowH + Gap) + RowH);
        private static SKRect JoinRect(SKRect row) => new(row.Right - 62, row.Top + 9, row.Right - 8, row.Bottom - 9);

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            float scale = Scale(rect), h = LayoutH();
            canvas.Save();
            canvas.Translate(rect.MidX, rect.MidY);
            canvas.Scale(scale);
            canvas.Translate(-LayoutW * 0.5f, -h * 0.5f);
            try { DrawContent(canvas, frame, h); }
            finally { canvas.Restore(); }
        }

        private void DrawContent(SKCanvas canvas, WidgetFrame frame, float h)
        {
            byte a = frame.Alpha;
            var text = frame.Theme.TextColor;
            var sub = frame.Theme.SubTextColor;
            var now = DateTime.Now;
            _shown = m._auth.SignedIn ? m._events.Where(e => e.End > now).Take(MaxRows).ToArray() : [];

            using var title = Ui.TextPaint(13.5f, text.WithAlpha(a), TextWeight.SemiBold);
            canvas.DrawText("Próximas 24 horas", PadX, 27f, title);
            var (accLabel, _) = GoogleUi.AccountButton(m._auth);
            GoogleUi.Button(canvas, AccountBtn, accLabel, frame, primary: !m._auth.SignedIn);

            using var body = Ui.TextPaint(12f, sub.WithAlpha(a));
            if (GoogleUi.AccountMessage(m._auth) is { } msg) canvas.DrawText(Ui.Ellipsize(msg, body, LayoutW - 2 * PadX), PadX, Top + 24f, body);
            else if (_shown.Length == 0) canvas.DrawText(m._error ? m.StatusText() : m._loaded ? "Nada na agenda nas próximas 24 horas." : "Carregando…", PadX, Top + 24f, body);

            using var rowBg = new SKPaint { IsAntialias = true, Color = text.WithAlpha((byte)(a * 0.07f)) };
            using var name = Ui.TextPaint(12.5f, text.WithAlpha(a), TextWeight.SemiBold);
            for (int i = 0; i < _shown.Length; i++)
            {
                var e = _shown[i];
                var r = RowRect(i);
                bool live = !e.AllDay && e.Start <= now;
                bool soon = !e.AllDay && !live && e.Start - now <= TimeSpan.FromMinutes(15);
                canvas.DrawRoundRect(r, 8f, 8f, rowBg);
                float right = e.JoinUrl != null ? JoinRect(r).Left - 8f : r.Right - 10f;
                canvas.DrawText(Ui.Ellipsize(e.Title, name, right - r.Left - 10f), r.Left + 10f, r.Top + 17f, name);
                using var when = Ui.TextPaint(11f, (live || soon ? Ui.Warn : sub).WithAlpha(a));
                canvas.DrawText(WhenText(e, now), r.Left + 10f, r.Top + 32f, when);
                if (e.JoinUrl != null) GoogleUi.Button(canvas, JoinRect(r), "Entrar", frame, primary: live || soon);
            }

            if (m._auth.SignedIn)
            {
                using var foot = Ui.TextPaint(11f, sub.WithAlpha(a));
                canvas.DrawText("Lembrete 5 min antes · " + m.StatusText(), PadX, h - 9f, foot);
            }
        }

        private static string WhenText(CalEvent e, DateTime now)
        {
            if (e.AllDay) return e.Start.Date == now.Date ? "Dia todo" : "Amanhã · dia todo";
            string day = e.Start.Date == now.Date ? "" : e.Start.Date == now.Date.AddDays(1) ? "Amanhã · " : e.Start.ToString("dd/MM · ", CultureInfo.InvariantCulture);
            string range = e.Start.ToString("HH:mm", CultureInfo.InvariantCulture) + "–" + e.End.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (e.Start <= now) return "Agora · até " + e.End.ToString("HH:mm", CultureInfo.InvariantCulture);
            var mins = (int)Math.Ceiling((e.Start - now).TotalMinutes);
            return day + range + (mins <= 60 ? $" · em {mins} min" : "");
        }

        public WidgetHit HitTest(float x, float y, SKRect rect)
        {
            float scale = Scale(rect);
            if (scale <= 0f) return WidgetHit.None;
            float lx = (x - rect.Width * 0.5f) / scale + LayoutW * 0.5f;
            float ly = (y - rect.Height * 0.5f) / scale + LayoutH() * 0.5f;
            if (AccountBtn.Contains(lx, ly)) return new WidgetHit(GoogleUi.AccountButton(m._auth).Action);
            for (int i = 0; i < _shown.Length; i++)
            {
                var r = RowRect(i);
                if (!r.Contains(lx, ly)) continue;
                if (_shown[i].JoinUrl != null && JoinRect(r).Contains(lx, ly)) return new WidgetHit("join:" + i);
                return new WidgetHit("open:" + i);
            }
            return WidgetHit.None;
        }

        public void OnAction(string? action, float x, float y)
        {
            if (GoogleUi.HandleAction(action, m._ctx, m._auth) || action == null) return;
            int colon = action.IndexOf(':');
            if (colon < 0 || !int.TryParse(action[(colon + 1)..], out int i) || i >= _shown.Length) return;
            var e = _shown[i];
            string? url = action.StartsWith("join:", StringComparison.Ordinal) ? e.JoinUrl : e.Link;
            if (url != null) GoogleUi.Open(url);
        }
    }
}
