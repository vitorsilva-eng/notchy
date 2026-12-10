using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.HomeAssistant;

/// <summary>
/// Home Assistant on the island. Pill: a house glyph, a link-state dot and how many pinned
/// lights/switches are on. Detail page: up to 8 pinned entities as tiles (click = toggle, scene or
/// script run, button press) plus "Entidades" (picker) and "Conexão" (URL + token).
/// The URL lives in the host settings ("ha.url"), the token in Credential Manager ("Notchy/ha/token"),
/// the pinned ids in "ha.pinned". State arrives over the WebSocket push channel; nothing polls.
/// </summary>
internal sealed class HaModule : INotchyModule
{
    internal const string ModuleKey = "ha";
    internal const string WidgetId = "dev.notchy.hub." + ModuleKey;
    internal const string UrlSetting = "ha.url";
    internal const string PinsSetting = "ha.pinned";
    internal const string TokenName = "token";
    internal const int MaxPins = 8;

    private readonly NotchyContext _ctx;
    private readonly HaClient _client;
    private readonly HashSet<string> _busy = new();
    private volatile string[] _pins;
    private string _pillLabel = "";
    private volatile bool _disposed;
    private volatile bool _configured;   // cached: a Credential Manager read per frame would be wasteful

    public HaModule(NotchyContext ctx)
    {
        _ctx = ctx;
        _pins = ParsePins(ctx.Host.GetSetting(PinsSetting, ""));
        _configured = CheckConfigured();
        _client = new HaClient(ReadConfig, () => _pins, OnClientChanged);
        _client.Start();
    }

    public string Key => ModuleKey;
    public TimeSpan PollInterval => TimeSpan.Zero;   // push only
    public bool IsConfigured => _configured;

    private bool CheckConfigured() => ReadBaseUri() != null && _ctx.Vault.Has(ModuleKey, TokenName);

    internal HaClient Client => _client;
    internal IReadOnlyList<string> Pins => _pins;
    internal NotchyContext Context => _ctx;

    public IAutoWidthWidget CreateWidget() => new Widget(this);

    public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;

    // ---- configuration ----

    internal Uri? ReadBaseUri() => NormalizeUrl(_ctx.Host.GetSetting(UrlSetting, ""));

    private (Uri?, string?) ReadConfig()
    {
        var uri = ReadBaseUri();
        return (uri, uri == null ? null : _ctx.Vault.Read(ModuleKey, TokenName));
    }

    /// <summary>"192.168.1.50:8123" → http://192.168.1.50:8123/. Null when it is not an http(s) URL.</summary>
    internal static Uri? NormalizeUrl(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        return new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
    }

    /// <summary>Called by the setup window after it saved a new URL and/or token.</summary>
    internal void ConfigChanged()
    {
        _configured = CheckConfigured();
        if (_disposed) return;
        _client.Restart();
        _ctx.Host.InvalidateWidgetLayout();
        _ctx.Host.InvalidateDetailPageSize();
    }

    internal void SetPins(IEnumerable<string> ids)
    {
        var list = ids.Where(HaDomains.Supported).Distinct(StringComparer.Ordinal).Take(MaxPins).ToArray();
        _pins = list;
        _ctx.Host.SetSetting(PinsSetting, string.Join(",", list));
        if (_disposed) return;
        _client.Restart();   // resubscribe to the new set
        _ctx.Host.InvalidateWidgetLayout();
        _ctx.Host.InvalidateDetailPageSize();
        _ctx.Host.RequestRedraw();
    }

    private static string[] ParsePins(string s)
        => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(HaDomains.Supported).Distinct(StringComparer.Ordinal).Take(MaxPins).ToArray();

    // ---- state shown on the island ----

    private int OnCount()
    {
        int n = 0;
        foreach (var id in _pins)
            if (_client.Get(id) is { } e && HaDomains.IsToggle(e.Domain) && e.IsOn) n++;
        return n;
    }

    private string PillLabel()
    {
        int on = _client.State == HaLinkState.Connected ? OnCount() : 0;
        return on > 0 ? $"Casa · {on}" : "Casa";
    }

    private SKColor DotColor() => _client.State switch
    {
        HaLinkState.Connected => Ui.Good,
        HaLinkState.Connecting or HaLinkState.Offline => Ui.Warn,
        HaLinkState.AuthFailed => Ui.Bad,
        _ => Ui.Muted,
    };

    private string StatusText() => _client.State switch
    {
        HaLinkState.Connected => "Conectado",
        HaLinkState.Connecting => "Conectando…",
        HaLinkState.Offline => "Sem conexão · tentando de novo",
        HaLinkState.AuthFailed => "Token recusado",
        _ => "Não configurado",
    };

    private void OnClientChanged()
    {
        if (_disposed) return;
        string label = PillLabel();
        if (label != Volatile.Read(ref _pillLabel))
        {
            Volatile.Write(ref _pillLabel, label);
            _ctx.Host.InvalidateWidgetLayout();
        }
        _ctx.Host.RequestRedraw();
    }

    private async Task ActivateAsync(string entityId)
    {
        lock (_busy) if (!_busy.Add(entityId)) return;
        _ctx.Host.RequestRedraw();
        try
        {
            bool ok = await _client.ActivateAsync(entityId);
            if (!ok) HubLog.Warn("[ha] service call failed");
        }
        finally
        {
            lock (_busy) _busy.Remove(entityId);
            if (!_disposed) _ctx.Host.RequestRedraw();
        }
    }

    private bool IsBusy(string id) { lock (_busy) return _busy.Contains(id); }

    internal void OpenSetup() => HaSetupWindow.Show(this);

    internal void OpenPicker()
    {
        if (!IsConfigured) { OpenSetup(); return; }
        HaPickerWindow.Show(this);
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await _client.DisposeAsync();
    }

    // ---- collapsed pill ----

    private sealed class Widget(HaModule m) : IAutoWidthWidget
    {
        private const float TextSize = 12.5f, IconW = 15f;
        private IPluginHost? _host;

        public string Id => WidgetId;
        public string DisplayName => "Home Assistant";
        public IDetailPage? DetailPage { get; } = new Detail(m);
        public bool WidthVaries => true;

        public Box? Layout(float availableHeight)
        {
            string label = m.PillLabel();
            Volatile.Write(ref m._pillLabel, label);
            return WidgetKit.Row(WidgetKit.Icon(IconW), WidgetKit.Gap(6f), WidgetKit.Text(label, TextSize, TextWeight.SemiBold));
        }

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            var c = WidgetKit.ContentRect(rect);
            float cy = c.MidY + frame.TextOffsetY;
            var fg = frame.Theme.TextColor.WithAlpha(frame.Alpha);
            DrawHouse(canvas, c.Left, cy, fg);
            using (var dot = new SKPaint { IsAntialias = true, Color = m.DotColor().WithAlpha(frame.Alpha) })
                canvas.DrawCircle(c.Left + IconW - 1.5f, cy + 4.5f, 2.6f, dot);
            using var text = new SKPaint
            {
                IsAntialias = true, TextSize = TextSize, Typeface = WidgetKit.Typeface(TextWeight.SemiBold), Color = fg,
            };
            canvas.DrawText(m.PillLabel(), c.Left + IconW + 6f, cy + 4.5f, text);
        }

        private static void DrawHouse(SKCanvas canvas, float left, float cy, SKColor color)
        {
            using var p = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, Color = color,
                StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round,
            };
            using var path = new SKPath();
            path.MoveTo(left + 1f, cy - 0.5f);
            path.LineTo(left + 6.5f, cy - 5.5f);
            path.LineTo(left + 12f, cy - 0.5f);
            path.MoveTo(left + 2.5f, cy - 1.5f);
            path.LineTo(left + 2.5f, cy + 5f);
            path.LineTo(left + 10.5f, cy + 5f);
            path.LineTo(left + 10.5f, cy - 1.5f);
            canvas.DrawPath(path, p);
        }

        // x/y are relative to the slot's top-left corner (NPS_PluginsAPI.md §6.5).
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

    private sealed class Detail(HaModule m) : IDetailPage
    {
        // Laid out in a fixed-width space and scaled into the (animating) rect (NPS_PluginsAPI.md §7.3).
        private const float LayoutW = 360f, PadX = 16f, Gap = 8f, TileH = 46f, Top = 42f, FooterH = 26f;
        private const float TileW = (LayoutW - 2 * PadX - Gap) / 2f;

        public float MeasureWidth() => LayoutW;
        public float MeasureHeight() => LayoutH();

        private int Rows() => m._pins.Length == 0 || !m.IsConfigured ? 1 : (m._pins.Length + 1) / 2;
        private float LayoutH() => Top + Rows() * (TileH + Gap) + FooterH + 14f;

        private float Scale(SKRect rect) => Math.Min(Math.Min(rect.Width / LayoutW, rect.Height / LayoutH()), 1f);

        private SKRect TileRect(int i)
        {
            float x = PadX + (i % 2) * (TileW + Gap);
            float y = Top + (i / 2) * (TileH + Gap);
            return new SKRect(x, y, x + TileW, y + TileH);
        }

        private SKRect PickBtn => new(PadX, LayoutH() - FooterH - 10f, PadX + 96f, LayoutH() - 10f);
        private SKRect SetupBtn => new(PickBtn.Right + 8f, PickBtn.Top, PickBtn.Right + 96f, PickBtn.Bottom);

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            float scale = Scale(rect), h = LayoutH();
            canvas.Save();
            canvas.Translate(rect.MidX, rect.MidY);
            canvas.Scale(scale);
            canvas.Translate(-LayoutW * 0.5f, -h * 0.5f);
            try { DrawContent(canvas, frame); }
            finally { canvas.Restore(); }
        }

        private void DrawContent(SKCanvas canvas, WidgetFrame frame)
        {
            byte a = frame.Alpha;
            var text = frame.Theme.TextColor;
            var sub = frame.Theme.SubTextColor;
            using var title = Ui.TextPaint(13.5f, text.WithAlpha(a), TextWeight.SemiBold);
            using var status = Ui.TextPaint(11.5f, sub.WithAlpha(a), align: SKTextAlign.Right);
            canvas.DrawText("Home Assistant", PadX, 26f, title);
            using (var dot = new SKPaint { IsAntialias = true, Color = m.DotColor().WithAlpha(a) })
            {
                float tw = status.MeasureText(m.StatusText());
                canvas.DrawCircle(LayoutW - PadX - tw - 8f, 22f, 3f, dot);
            }
            canvas.DrawText(m.StatusText(), LayoutW - PadX, 26f, status);

            using var body = Ui.TextPaint(12f, sub.WithAlpha(a));
            if (!m.IsConfigured)
            {
                canvas.DrawText("Informe o endereço e o token do Home Assistant.", PadX, Top + 26f, body);
            }
            else if (m._pins.Length == 0)
            {
                canvas.DrawText("Nenhuma entidade fixada. Use \"Entidades\".", PadX, Top + 26f, body);
            }
            else
            {
                for (int i = 0; i < m._pins.Length; i++) DrawTile(canvas, TileRect(i), m._pins[i], frame);
            }

            Button(canvas, PickBtn, "Entidades", frame, enabled: m.IsConfigured);
            Button(canvas, SetupBtn, "Conexão", frame, enabled: true);
        }

        private void DrawTile(SKCanvas canvas, SKRect r, string id, WidgetFrame frame)
        {
            var e = m._client.Get(id);
            bool connected = m._client.State == HaLinkState.Connected;
            bool on = e != null && HaDomains.IsToggle(e.Domain) && e.IsOn;
            bool busy = m.IsBusy(id);
            float dim = !connected || e == null || e.Unavailable ? 0.45f : busy ? 0.65f : 1f;
            byte a = (byte)(frame.Alpha * dim);

            var baseColor = on ? (HaDomains.DomainOf(id) == "light" ? new SKColor(245, 200, 90) : Ui.Accent) : frame.Theme.TextColor;
            using var bg = new SKPaint { IsAntialias = true, Color = baseColor.WithAlpha((byte)(a * (on ? 0.30f : 0.10f))) };
            canvas.DrawRoundRect(r, 9f, 9f, bg);

            using var name = Ui.TextPaint(12.5f, frame.Theme.TextColor.WithAlpha(a), TextWeight.SemiBold);
            using var state = Ui.TextPaint(11f, (on ? baseColor : frame.Theme.SubTextColor).WithAlpha(a));
            string label = e?.Name ?? id;
            canvas.DrawText(Ui.Ellipsize(label, name, r.Width - 20f), r.Left + 10f, r.Top + 19f, name);
            canvas.DrawText(HaDomains.StateLabel(e), r.Left + 10f, r.Top + 36f, state);
        }

        private static void Button(SKCanvas canvas, SKRect r, string label, WidgetFrame frame, bool enabled)
        {
            byte a = (byte)(frame.Alpha * (enabled ? 1f : 0.4f));
            using var bg = new SKPaint { IsAntialias = true, Color = frame.Theme.TextColor.WithAlpha((byte)(a * 0.14f)) };
            using var fg = Ui.TextPaint(12f, frame.Theme.TextColor.WithAlpha(a), TextWeight.SemiBold, SKTextAlign.Center);
            canvas.DrawRoundRect(r, 6f, 6f, bg);
            canvas.DrawText(label, r.MidX, r.MidY + 4f, fg);
        }

        // x/y are relative to the rect's top-left corner; map them back to layout space.
        public WidgetHit HitTest(float x, float y, SKRect rect)
        {
            float scale = Scale(rect);
            if (scale <= 0f) return WidgetHit.None;
            float lx = (x - rect.Width * 0.5f) / scale + LayoutW * 0.5f;
            float ly = (y - rect.Height * 0.5f) / scale + LayoutH() * 0.5f;
            if (PickBtn.Contains(lx, ly)) return m.IsConfigured ? new WidgetHit("pick") : WidgetHit.None;
            if (SetupBtn.Contains(lx, ly)) return new WidgetHit("setup");
            if (m.IsConfigured && m._client.State == HaLinkState.Connected)
            {
                var pins = m._pins;
                for (int i = 0; i < pins.Length; i++)
                    if (TileRect(i).Contains(lx, ly)) return new WidgetHit("tile:" + pins[i]);
            }
            return WidgetHit.None;
        }

        public void OnAction(string? action, float x, float y)
        {
            if (action == "pick") m.OpenPicker();
            else if (action == "setup") m.OpenSetup();
            else if (action != null && action.StartsWith("tile:", StringComparison.Ordinal))
                _ = m.ActivateAsync(action[5..]);
        }
    }
}
