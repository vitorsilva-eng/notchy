using System.Globalization;
using System.Text.Json;
using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.Google;

internal sealed record MailItem(string Id, string ThreadId, string From, string Subject, DateTime Received);

/// <summary>
/// Gmail on the island (read-only scope). Pill: an envelope and the unread conversations in the
/// inbox. Detail page: the 5 newest unread messages, sender and subject; click opens the thread in
/// the browser. Every 3 minutes: the INBOX label (unread count) and the ids of the newest unread
/// messages; headers are fetched only for ids not seen before. Nothing is written to disk.
/// </summary>
internal sealed class GmailModule : INotchyModule
{
    internal const string ModuleKey = "gmail";
    internal const string WidgetId = "dev.notchy.hub." + ModuleKey;
    private const string Api = "https://gmail.googleapis.com/gmail/v1/users/me/";
    private const int Shown = 5;

    private readonly NotchyContext _ctx;
    private readonly GoogleAuth _auth;
    private readonly Dictionary<string, MailItem> _known = new(StringComparer.Ordinal);
    private volatile MailItem[] _items = [];
    private volatile int _unread = -1;
    private string? _email;
    private DateTime? _lastOkUtc;
    private string? _errorText;   // set when Google answered 403 (API off in the Cloud project)
    private bool _error;
    private volatile bool _disposed;
    private string _pillLabel = "";

    public GmailModule(NotchyContext ctx)
    {
        _ctx = ctx;
        _auth = GoogleAuth.For(ctx);
        _auth.Changed += OnAuthChanged;
    }

    public string Key => ModuleKey;
    public TimeSpan PollInterval => TimeSpan.FromMinutes(3);
    public bool IsConfigured => _auth.SignedIn;

    public IAutoWidthWidget CreateWidget() => new Widget(this);

    private void OnAuthChanged()
    {
        if (_disposed) return;
        if (_auth.SignedIn) _ctx.Scheduler.RunSoon(ModuleKey);
        else { _items = []; _unread = -1; _email = null; lock (_known) _known.Clear(); }
        Changed();
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (!_auth.SignedIn) return;
        try
        {
            if (_email == null)
                using (var p = await _auth.GetJsonAsync(Api + "profile?fields=emailAddress", ct).ConfigureAwait(false))
                    _email = p?.RootElement.TryGetProperty("emailAddress", out var e) == true ? e.GetString() : null;

            using var label = await _auth.GetJsonAsync(Api + "labels/INBOX?fields=threadsUnread", ct).ConfigureAwait(false);
            if (label == null) return;
            int unread = label.RootElement.TryGetProperty("threadsUnread", out var tu) && tu.TryGetInt32(out int n) ? n : 0;

            using var list = await _auth.GetJsonAsync(Api + $"messages?q={Uri.EscapeDataString("is:unread in:inbox")}&maxResults={Shown}&fields=messages(id,threadId)", ct).ConfigureAwait(false);
            var ids = new List<(string Id, string Thread)>();
            if (list != null && list.RootElement.TryGetProperty("messages", out var msgs))
                foreach (var m in msgs.EnumerateArray())
                    ids.Add((m.GetProperty("id").GetString()!, m.GetProperty("threadId").GetString()!));

            var items = new List<MailItem>();
            foreach (var (id, thread) in ids)
            {
                MailItem? item;
                lock (_known) _known.TryGetValue(id, out item);
                item ??= await FetchAsync(id, thread, ct).ConfigureAwait(false);
                if (item != null) items.Add(item);
            }
            lock (_known)
            {
                _known.Clear();
                foreach (var i in items) _known[i.Id] = i;
            }
            _items = items.ToArray();
            _unread = unread;
            _lastOkUtc = DateTime.UtcNow;
            _error = false;
            _errorText = null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _error = true;
            _errorText = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden }
                ? "A Gmail API está desativada no projeto do Google Cloud."
                : null;
            throw;
        }
        finally { Changed(); }
    }

    private async Task<MailItem?> FetchAsync(string id, string thread, CancellationToken ct)
    {
        using var doc = await _auth.GetJsonAsync(
            Api + $"messages/{Uri.EscapeDataString(id)}?format=metadata&metadataHeaders=From&metadataHeaders=Subject&fields=internalDate,payload/headers", ct).ConfigureAwait(false);
        if (doc == null) return null;
        var root = doc.RootElement;
        string from = "", subject = "";
        if (root.TryGetProperty("payload", out var p) && p.TryGetProperty("headers", out var hs))
            foreach (var h in hs.EnumerateArray())
            {
                string name = h.GetProperty("name").GetString() ?? "";
                string value = h.GetProperty("value").GetString() ?? "";
                if (name.Equals("From", StringComparison.OrdinalIgnoreCase)) from = SenderName(value);
                else if (name.Equals("Subject", StringComparison.OrdinalIgnoreCase)) subject = value;
            }
        var when = root.TryGetProperty("internalDate", out var d) && long.TryParse(d.GetString(), out long ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime : DateTime.Now;
        return new MailItem(id, thread, from, subject.Length == 0 ? "(sem assunto)" : subject, when);
    }

    /// <summary>Reads one message's text (only on this click) and hands it to the AI module.</summary>
    private async Task SummarizeAsync(MailItem item)
    {
        if (_ctx.AskAi is not { } ask) return;
        try
        {
            using var doc = await _auth.GetJsonAsync(Api + $"messages/{Uri.EscapeDataString(item.Id)}?format=full&fields=payload", CancellationToken.None).ConfigureAwait(false);
            string body = doc != null && doc.RootElement.TryGetProperty("payload", out var p) ? MailText.Extract(p) : "";
            if (body.Length == 0) { HubLog.Info("[gmail] message without text"); return; }
            ask("Resuma este e-mail em poucas linhas e diga se preciso fazer algo.", "E-mail", $"De: {item.From}\nAssunto: {item.Subject}\n\n{body}");
        }
        catch (Exception ex) { HubLog.Warn($"[gmail] summary: {ex.GetType().Name}"); }
    }

    /// <summary>"Ana Silva &lt;ana@x.com&gt;" → "Ana Silva"; "ana@x.com" → "ana@x.com".</summary>
    internal static string SenderName(string from)
    {
        from = from.Trim();
        int lt = from.IndexOf('<');
        if (lt > 0)
        {
            string name = from[..lt].Trim().Trim('"').Trim();
            if (name.Length > 0) return name;
        }
        return from.Trim('<', '>', ' ');
    }

    private string PillLabel() => _auth.SignedIn && _unread > 0 ? _unread.ToString(CultureInfo.InvariantCulture) : "";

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

    private string ThreadUrl(string threadId)
        => "https://mail.google.com/mail/" + (_email != null ? "?authuser=" + Uri.EscapeDataString(_email) : "") + "#inbox/" + Uri.EscapeDataString(threadId);

    private string InboxUrl() => "https://mail.google.com/mail/" + (_email != null ? "?authuser=" + Uri.EscapeDataString(_email) : "") + "#inbox";

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _auth.Changed -= OnAuthChanged;
        return ValueTask.CompletedTask;
    }

    // ---- collapsed pill ----

    private sealed class Widget(GmailModule m) : IAutoWidthWidget
    {
        private const float TextSize = 12.5f, IconW = 14f;
        private IPluginHost? _host;

        public string Id => WidgetId;
        public string DisplayName => "Gmail";
        public IDetailPage? DetailPage { get; } = new Detail(m);
        public bool WidthVaries => true;

        public Box? Layout(float availableHeight)
        {
            string label = m.PillLabel();
            Volatile.Write(ref m._pillLabel, label);
            return label.Length == 0
                ? WidgetKit.Row(WidgetKit.Icon(IconW))
                : WidgetKit.Row(WidgetKit.Icon(IconW), WidgetKit.Gap(5f), WidgetKit.Text(label, TextSize, TextWeight.SemiBold));
        }

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            var c = WidgetKit.ContentRect(rect);
            float cy = c.MidY + frame.TextOffsetY, x = c.Left;
            var fg = frame.Theme.TextColor.WithAlpha(frame.Alpha);
            using (var p = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, Color = fg,
                StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round,
            })
            {
                var env = new SKRect(x + 0.5f, cy - 5f, x + 13.5f, cy + 5f);
                canvas.DrawRoundRect(env, 1.8f, 1.8f, p);
                using var flap = new SKPath();
                flap.MoveTo(env.Left + 1f, env.Top + 1f);
                flap.LineTo(env.MidX, cy + 0.8f);
                flap.LineTo(env.Right - 1f, env.Top + 1f);
                canvas.DrawPath(flap, p);
            }
            string label = m.PillLabel();
            if (label.Length > 0)
            {
                using var text = new SKPaint { IsAntialias = true, TextSize = TextSize, Typeface = WidgetKit.Typeface(TextWeight.SemiBold), Color = fg };
                canvas.DrawText(label, x + IconW + 5f, cy + 4.5f, text);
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

    private sealed class Detail(GmailModule m) : IDetailPage
    {
        private const float LayoutW = 380f, PadX = 14f, Top = 42f, RowH = 40f, Gap = 4f, FootH = 24f;
        private static readonly SKRect OpenBtn = new(LayoutW - PadX - 168, 12, LayoutW - PadX - 76, 34);
        private static readonly SKRect AccountBtn = new(LayoutW - PadX - 70, 12, LayoutW - PadX, 34);
        private MailItem[] _shown = [];

        public float MeasureWidth() => LayoutW;
        public float MeasureHeight() => LayoutH();

        private int Rows() => Math.Clamp(m._auth.SignedIn ? m._items.Length : 1, 1, Shown);
        private float LayoutH() => Top + Rows() * (RowH + Gap) + FootH;
        private float Scale(SKRect rect) => Math.Min(Math.Min(rect.Width / LayoutW, rect.Height / LayoutH()), 1f);
        private static SKRect RowRect(int i) => new(PadX, Top + i * (RowH + Gap), LayoutW - PadX, Top + i * (RowH + Gap) + RowH);

        private static SKRect AskRect(SKRect row) => new(row.Right - 66, row.Top + 20, row.Right - 6, row.Bottom - 3);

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
            _shown = m._auth.SignedIn ? m._items : [];

            using var title = Ui.TextPaint(13.5f, text.WithAlpha(a), TextWeight.SemiBold);
            canvas.DrawText("Gmail", PadX, 27f, title);
            var (accLabel, _) = GoogleUi.AccountButton(m._auth);
            GoogleUi.Button(canvas, OpenBtn, "Abrir Gmail", frame, enabled: m._auth.SignedIn);
            GoogleUi.Button(canvas, AccountBtn, accLabel, frame, primary: !m._auth.SignedIn);

            using var body = Ui.TextPaint(12f, sub.WithAlpha(a));
            if (GoogleUi.AccountMessage(m._auth) is { } msg) canvas.DrawText(Ui.Ellipsize(msg, body, LayoutW - 2 * PadX), PadX, Top + 24f, body);
            else if (_shown.Length == 0) canvas.DrawText(m._error ? m.StatusText() : m._unread < 0 ? "Carregando…" : "Nenhum e-mail não lido na caixa de entrada.", PadX, Top + 24f, body);

            var now = DateTime.Now;
            using var rowBg = new SKPaint { IsAntialias = true, Color = text.WithAlpha((byte)(a * 0.07f)) };
            using var from = Ui.TextPaint(12.5f, text.WithAlpha(a), TextWeight.SemiBold);
            using var subj = Ui.TextPaint(11.5f, sub.WithAlpha(a));
            using var age = Ui.TextPaint(11f, sub.WithAlpha(a), align: SKTextAlign.Right);
            for (int i = 0; i < _shown.Length; i++)
            {
                var it = _shown[i];
                var r = RowRect(i);
                canvas.DrawRoundRect(r, 8f, 8f, rowBg);
                string when = GoogleUi.Age(it.Received, now);
                float ageW = age.MeasureText(when) + 8f;
                canvas.DrawText(Ui.Ellipsize(it.From, from, r.Width - 20f - ageW), r.Left + 10f, r.Top + 17f, from);
                canvas.DrawText(when, r.Right - 10f, r.Top + 17f, age);
                bool canAsk = m._ctx.AskAi != null;
                canvas.DrawText(Ui.Ellipsize(it.Subject, subj, r.Width - (canAsk ? 84f : 20f)), r.Left + 10f, r.Top + 32f, subj);
                if (canAsk) GoogleUi.Button(canvas, AskRect(r), "Resumir", frame);
            }

            if (m._auth.SignedIn)
            {
                using var foot = Ui.TextPaint(11f, sub.WithAlpha(a));
                string left = m._unread > 0 ? $"{m._unread} não lidas · " : "";
                canvas.DrawText(Ui.Ellipsize(left + (m._email ?? "") + " · " + m.StatusText(), foot, LayoutW - 2 * PadX), PadX, h - 9f, foot);
            }
        }

        public WidgetHit HitTest(float x, float y, SKRect rect)
        {
            float scale = Scale(rect);
            if (scale <= 0f) return WidgetHit.None;
            float lx = (x - rect.Width * 0.5f) / scale + LayoutW * 0.5f;
            float ly = (y - rect.Height * 0.5f) / scale + LayoutH() * 0.5f;
            if (OpenBtn.Contains(lx, ly)) return m._auth.SignedIn ? new WidgetHit("inbox") : WidgetHit.None;
            if (AccountBtn.Contains(lx, ly)) return new WidgetHit(GoogleUi.AccountButton(m._auth).Action);
            for (int i = 0; i < _shown.Length; i++)
                if (RowRect(i).Contains(lx, ly))
                    return new WidgetHit(m._ctx.AskAi != null && AskRect(RowRect(i)).Contains(lx, ly)
                        ? "ask:" + _shown[i].Id : "thread:" + _shown[i].ThreadId);
            return WidgetHit.None;
        }

        public void OnAction(string? action, float x, float y)
        {
            if (GoogleUi.HandleAction(action, m._ctx, m._auth)) return;
            if (action?.StartsWith("ask:", StringComparison.Ordinal) == true)
            {
                if (m._items.FirstOrDefault(i => i.Id == action[4..]) is { } item) _ = m.SummarizeAsync(item);
            }
            else if (action == "inbox") GoogleUi.Open(m.InboxUrl());
            else if (action?.StartsWith("thread:", StringComparison.Ordinal) == true) GoogleUi.Open(m.ThreadUrl(action[7..]));
        }
    }
}
