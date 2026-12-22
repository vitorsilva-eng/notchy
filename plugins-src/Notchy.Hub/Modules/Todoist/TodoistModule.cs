using System.Diagnostics;
using System.Globalization;
using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.Todoist;

/// <summary>
/// Todoist on the island. Pill: a check glyph and how many tasks are due today (overdue
/// included), with a red dot when something is overdue. Detail page: overdue + today, click the
/// circle to complete, click the text to open the task in Todoist; "Adicionar" uses Todoist's quick
/// add (natural-language dates, #projeto, p1). The personal API token lives in Credential Manager
/// ("Notchy/todoist/token"). Sync every 2 minutes, incremental.
/// </summary>
internal sealed class TodoistModule : INotchyModule
{
    internal const string ModuleKey = "todoist";
    internal const string WidgetId = "dev.notchy.hub." + ModuleKey;
    internal const string TokenName = "token";

    private readonly NotchyContext _ctx;
    private readonly TodoistClient _client;
    private readonly CancellationTokenSource _cts = new();
    private volatile bool _configured;
    private volatile bool _disposed;
    private string _pillLabel = "";
    private string? _notice;   // short message on the page after an action ("Tarefa adicionada")

    public TodoistModule(NotchyContext ctx)
    {
        _ctx = ctx;
        _configured = ctx.Vault.Has(ModuleKey, TokenName);
        _client = new TodoistClient(ctx, () => ctx.Vault.Read(ModuleKey, TokenName));
        _client.Changed += OnChanged;
        if (_configured) ctx.AddTask = AddTask;
    }

    private Task<bool> AddTask(string title, string description) => _client.AddTaskAsync(title, description, _cts.Token);

    public string Key => ModuleKey;
    public TimeSpan PollInterval => TimeSpan.FromMinutes(2);
    public bool IsConfigured => _configured;
    internal TodoistClient Client => _client;

    public IAutoWidthWidget CreateWidget() => new Widget(this);

    public Task RefreshAsync(CancellationToken ct) => _configured ? _client.SyncAsync(ct) : Task.CompletedTask;

    private void OnChanged()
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

    private string PillLabel()
    {
        if (!_configured) return "";
        int n = _client.Today(DateTime.Now).Length;
        return n > 0 ? n.ToString(CultureInfo.InvariantCulture) : "";
    }

    private bool HasOverdue()
    {
        var now = DateTime.Now;
        return _client.Snapshot().Any(t => t.IsOverdue(now));
    }

    private string StatusText() => _client.State switch
    {
        _ when !_configured => "Sem token",
        TodoistState.AuthFailed => "Token recusado",
        TodoistState.Error => "Sem conexão · tentando de novo",
        _ => _client.LastSyncUtc is { } t ? "Atualizado " + t.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) : "Sincronizando…",
    };

    internal void OpenToken()
    {
        CredentialWindow.Show(_ctx, ModuleKey, TokenName, "Token do Todoist",
            "Todoist → Configurações → Integrações → Desenvolvedor → Token de API", saved =>
            {
                if (!saved) return;
                _client.Reset();
                _configured = true;
                _ctx.AddTask = AddTask;
                HubLog.Info("[todoist] token saved");
                _ctx.Scheduler.RunSoon(ModuleKey);
                OnChanged();
            });
    }

    internal void OpenQuickAdd()
    {
        if (!_configured) { OpenToken(); return; }
        TextPromptWindow.Show(_ctx.Host, "Nova tarefa no Todoist",
            "Datas em linguagem natural, #projeto, @etiqueta, p1 a p4", "Ex.: Pagar conta amanhã 9h p1", "Adicionar",
            text => _ = QuickAddAsync(text));
    }

    private async Task QuickAddAsync(string text)
    {
        bool ok = await _client.QuickAddAsync(text, _cts.Token);
        Notice(ok ? "Tarefa adicionada" : "Não foi possível adicionar");
    }

    private async Task CloseAsync(string id)
    {
        bool ok = await _client.CloseAsync(id, _cts.Token);
        Notice(ok ? "Concluída" : "Não foi possível concluir");
        if (!ok) _ctx.Scheduler.RunSoon(ModuleKey);   // bring the row back
    }

    private void Notice(string text)
    {
        _notice = text;
        OnChanged();
        _ = Task.Delay(3000).ContinueWith(_ => { if (_notice == text) { _notice = null; if (!_disposed) _ctx.Host.RequestRedraw(); } }, TaskScheduler.Default);
    }

    private static void OpenTask(string id)
    {
        try { Process.Start(new ProcessStartInfo("https://app.todoist.com/app/task/" + Uri.EscapeDataString(id)) { UseShellExecute = true }); }
        catch (Exception ex) { HubLog.Warn($"[todoist] open task: {ex.Message}"); }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_ctx.AddTask == AddTask) _ctx.AddTask = null;
        _cts.Cancel();
        _client.Changed -= OnChanged;
        return ValueTask.CompletedTask;
    }

    // Todoist priority 4 = p1 (red) … 1 = p4 (none).
    private static SKColor PriorityColor(int p, SKColor normal) => p switch
    {
        4 => new SKColor(235, 90, 80),
        3 => new SKColor(240, 160, 60),
        2 => new SKColor(100, 150, 240),
        _ => normal,
    };

    // ---- collapsed pill ----

    private sealed class Widget(TodoistModule m) : IAutoWidthWidget
    {
        private const float TextSize = 12.5f, IconW = 13f;
        private IPluginHost? _host;

        public string Id => WidgetId;
        public string DisplayName => "Todoist";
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
                StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round,
            })
            {
                canvas.DrawCircle(x + 6.5f, cy, 6f, p);
                using var path = new SKPath();
                path.MoveTo(x + 3.8f, cy + 0.2f);
                path.LineTo(x + 5.8f, cy + 2.3f);
                path.LineTo(x + 9.4f, cy - 2f);
                canvas.DrawPath(path, p);
            }
            if (m._configured && m.HasOverdue())
            {
                using var dot = new SKPaint { IsAntialias = true, Color = Ui.Bad.WithAlpha(frame.Alpha) };
                canvas.DrawCircle(x + IconW - 1f, cy - 5f, 2.8f, dot);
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

    private sealed class Detail(TodoistModule m) : IDetailPage
    {
        private const float LayoutW = 380f, PadX = 14f, Top = 42f, RowH = 40f, Gap = 4f, FootH = 24f;
        private const int Visible = 6;
        private static readonly SKRect AddBtn = new(LayoutW - PadX - 150, 12, LayoutW - PadX - 66, 34);
        private static readonly SKRect TokenBtn = new(LayoutW - PadX - 60, 12, LayoutW - PadX, 34);
        private int _scroll;
        private TodoTask[] _shown = [];

        public float MeasureWidth() => LayoutW;
        public float MeasureHeight() => LayoutH();
        public bool WantsWheel => true;

        private int Rows() => Math.Clamp(m._configured ? m._client.Today(DateTime.Now).Length : 1, 1, Visible);
        private float LayoutH() => Top + Rows() * (RowH + Gap) + FootH;
        private float Scale(SKRect rect) => Math.Min(Math.Min(rect.Width / LayoutW, rect.Height / LayoutH()), 1f);
        private static SKRect RowRect(int i) => new(PadX, Top + i * (RowH + Gap), LayoutW - PadX, Top + i * (RowH + Gap) + RowH);
        private static SKRect CheckRect(SKRect row) => new(row.Left, row.Top, row.Left + 34, row.Bottom);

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
            var tasks = m._configured ? m._client.Today(now) : [];
            _scroll = Math.Clamp(_scroll, 0, Math.Max(0, tasks.Length - Visible));
            _shown = tasks.Skip(_scroll).Take(Visible).ToArray();

            using var title = Ui.TextPaint(13.5f, text.WithAlpha(a), TextWeight.SemiBold);
            canvas.DrawText("Hoje no Todoist", PadX, 27f, title);
            Button(canvas, AddBtn, "Adicionar", frame);
            Button(canvas, TokenBtn, "Token", frame);

            using var body = Ui.TextPaint(12f, sub.WithAlpha(a));
            if (!m._configured)
                canvas.DrawText("Cole o token de API do Todoist em \"Token\".", PadX, Top + 24f, body);
            else if (tasks.Length == 0)
                canvas.DrawText(m._client.State == TodoistState.Ok ? "Nada para hoje." : m.StatusText(), PadX, Top + 24f, body);

            using var rowBg = new SKPaint { IsAntialias = true, Color = text.WithAlpha((byte)(a * 0.07f)) };
            using var line = Ui.TextPaint(12.5f, text.WithAlpha(a));
            for (int i = 0; i < _shown.Length; i++)
            {
                var t = _shown[i];
                var r = RowRect(i);
                canvas.DrawRoundRect(r, 8f, 8f, rowBg);
                using (var circle = new SKPaint
                {
                    IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f,
                    Color = PriorityColor(t.Priority, sub).WithAlpha(a),
                })
                    canvas.DrawCircle(r.Left + 17f, r.MidY, 7f, circle);
                float tx = r.Left + 34f;
                canvas.DrawText(Ui.Ellipsize(t.Content, line, r.Right - tx - 10f), tx, r.Top + 17f, line);
                bool late = t.IsOverdue(now);
                using var when = Ui.TextPaint(11f, (late ? Ui.Bad : sub).WithAlpha(a));
                canvas.DrawText(WhenText(t, now) + (t.Recurring ? " · repete" : ""), tx, r.Top + 32f, when);
            }

            if (tasks.Length > Visible)
            {
                float trackH = Visible * (RowH + Gap) - Gap;
                float thumbH = Math.Max(18f, trackH * Visible / tasks.Length);
                float y = Top + (trackH - thumbH) * _scroll / Math.Max(1, tasks.Length - Visible);
                using var bar = new SKPaint { IsAntialias = true, Color = text.WithAlpha((byte)(a * 0.25f)) };
                canvas.DrawRoundRect(new SKRect(LayoutW - 6f, y, LayoutW - 3f, y + thumbH), 1.5f, 1.5f, bar);
            }

            using var foot = Ui.TextPaint(11f, sub.WithAlpha(a));
            string footer = m._notice ?? (tasks.Length > 0 ? $"{tasks.Length} para hoje · {m.StatusText()}" : m.StatusText());
            canvas.DrawText(footer, PadX, h - 9f, foot);
        }

        private static string WhenText(TodoTask t, DateTime now)
        {
            var today = DateOnly.FromDateTime(now);
            string time = t.DueLocal is { } at ? at.ToString("HH:mm", CultureInfo.InvariantCulture) : "";
            if (t.DueDate < today)
            {
                int days = today.DayNumber - t.DueDate.DayNumber;
                string ago = days == 1 ? "ontem" : $"há {days} dias";
                return "Atrasada · " + ago;
            }
            if (time.Length > 0) return (t.IsOverdue(now) ? "Atrasada · " : "") + time;
            return "Hoje";
        }

        private static void Button(SKCanvas canvas, SKRect r, string label, WidgetFrame frame)
        {
            using var bg = new SKPaint { IsAntialias = true, Color = frame.Theme.TextColor.WithAlpha((byte)(frame.Alpha * 0.12f)) };
            using var fg = Ui.TextPaint(11.5f, frame.Theme.TextColor.WithAlpha(frame.Alpha), TextWeight.SemiBold, SKTextAlign.Center);
            canvas.DrawRoundRect(r, 6f, 6f, bg);
            canvas.DrawText(label, r.MidX, r.MidY + 4f, fg);
        }

        public WidgetHit HitTest(float x, float y, SKRect rect)
        {
            float scale = Scale(rect);
            if (scale <= 0f) return WidgetHit.None;
            float lx = (x - rect.Width * 0.5f) / scale + LayoutW * 0.5f;
            float ly = (y - rect.Height * 0.5f) / scale + LayoutH() * 0.5f;
            if (AddBtn.Contains(lx, ly)) return new WidgetHit("add");
            if (TokenBtn.Contains(lx, ly)) return new WidgetHit("token");
            for (int i = 0; i < _shown.Length; i++)
            {
                var r = RowRect(i);
                if (!r.Contains(lx, ly)) continue;
                return new WidgetHit((CheckRect(r).Contains(lx, ly) ? "close:" : "open:") + _shown[i].Id);
            }
            return WidgetHit.None;
        }

        public void OnAction(string? action, float x, float y)
        {
            if (action == null) return;
            if (action == "add") m.OpenQuickAdd();
            else if (action == "token") m.OpenToken();
            else if (action.StartsWith("close:", StringComparison.Ordinal)) _ = m.CloseAsync(action[6..]);
            else if (action.StartsWith("open:", StringComparison.Ordinal)) OpenTask(action[5..]);
        }

        public void OnWheel(int delta, float x, float y)
        {
            _scroll += delta > 0 ? -1 : 1;
            m._ctx.Host.RequestRedraw();
        }
    }
}
