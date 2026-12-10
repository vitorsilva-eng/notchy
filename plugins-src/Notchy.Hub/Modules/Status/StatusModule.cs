using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.Status;

/// <summary>
/// Diagnostic module (off by default): a small "Hub" pill whose detail page shows what the shared
/// core is doing (scheduler runs, HTTP requests, vault check). It makes no network calls; its
/// 60-second job only proves the scheduler works. Useful while building the real modules.
/// </summary>
internal sealed class StatusModule : INotchyModule
{
    internal const string WidgetId = "dev.notchy.hub.status";
    private const string VaultName = "test";

    private readonly NotchyContext _ctx;
    private DateTime _lastRefreshLocal;
    private long _refreshes;
    private volatile bool _vaultHasTest;

    public StatusModule(NotchyContext ctx)
    {
        _ctx = ctx;
        _vaultHasTest = ctx.Vault.Has(Key, VaultName);
    }

    public string Key => "status";
    public TimeSpan PollInterval => TimeSpan.FromSeconds(60);
    public bool IsConfigured => true;

    public IAutoWidthWidget CreateWidget() => new Widget(this);

    public Task RefreshAsync(CancellationToken ct)
    {
        _lastRefreshLocal = DateTime.Now;
        Interlocked.Increment(ref _refreshes);
        _vaultHasTest = _ctx.Vault.Has(Key, VaultName);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private string[] Lines()
    {
        int on = ModuleCatalog.All.Count(m => _ctx.IsModuleEnabled(m.Key));
        string last = _lastRefreshLocal == default ? "ainda não" : _lastRefreshLocal.ToString("HH:mm:ss");
        return
        [
            $"Módulos ligados: {on} de {ModuleCatalog.All.Count}",
            $"Agendador: {_ctx.Scheduler.Runs} execuções · última {last}" + (_ctx.Scheduler.SessionLocked ? " · bloqueado" : ""),
            _ctx.HttpCreated ? $"HTTP: {_ctx.HttpRequests} requisições" : "HTTP: não iniciado (nenhum módulo usou)",
            _vaultHasTest ? "Cofre: credencial de teste salva" : "Cofre: sem credencial de teste",
        ];
    }

    private void OpenVaultTest()
    {
        CredentialWindow.Show(_ctx, Key, VaultName, "Teste do cofre",
            "Cole ou digite qualquer texto para testar o cofre.",
            saved => { if (saved) _vaultHasTest = true; });
    }

    private void DeleteVaultTest()
    {
        _ctx.Vault.Delete(Key, VaultName);
        _vaultHasTest = false;
    }

    // ---- collapsed pill ----

    private sealed class Widget(StatusModule m) : IAutoWidthWidget
    {
        private IPluginHost? _host;

        public string Id => WidgetId;
        public string DisplayName => "Notchy Hub";
        public IDetailPage? DetailPage { get; } = new Detail(m);

        public Box? Layout(float availableHeight) => WidgetKit.Row(
            WidgetKit.Icon(7f), WidgetKit.Gap(6f), WidgetKit.Text("Hub", 12.5f, TextWeight.SemiBold));

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            var c = WidgetKit.ContentRect(rect);
            float cy = c.MidY + frame.TextOffsetY;
            using var dot = new SKPaint { IsAntialias = true, Color = new SKColor(110, 200, 140, frame.Alpha) };
            canvas.DrawCircle(c.Left + 3.5f, cy, 3.5f, dot);
            using var text = new SKPaint
            {
                IsAntialias = true, TextSize = 12.5f, Typeface = WidgetKit.Typeface(TextWeight.SemiBold),
                Color = frame.Theme.TextColor.WithAlpha(frame.Alpha),
            };
            canvas.DrawText("Hub", c.Left + 13f, cy + 4.5f, text);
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

    private sealed class Detail(StatusModule m) : IDetailPage
    {
        // Laid out in a fixed 340×158 space and scaled into the (animating) rect (NPS_PluginsAPI.md §7.3).
        private const float LayoutW = 340f, LayoutH = 158f, PadX = 18f, LineH = 20f;
        private static readonly SKRect TestBtn = new(PadX, LayoutH - 36f, PadX + 118f, LayoutH - 12f);
        private static readonly SKRect DeleteBtn = new(TestBtn.Right + 8f, LayoutH - 36f, TestBtn.Right + 82f, LayoutH - 12f);

        public float MeasureWidth() => LayoutW;
        public float MeasureHeight() => LayoutH;

        private static float Scale(SKRect rect) => Math.Min(Math.Min(rect.Width / LayoutW, rect.Height / LayoutH), 1f);

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            float scale = Scale(rect);
            canvas.Save();
            canvas.Translate(rect.MidX, rect.MidY);
            canvas.Scale(scale);
            canvas.Translate(-LayoutW * 0.5f, -LayoutH * 0.5f);
            try
            {
                using var title = new SKPaint
                {
                    IsAntialias = true, TextSize = 13.5f, Typeface = WidgetKit.Typeface(TextWeight.SemiBold),
                    Color = frame.Theme.TextColor.WithAlpha(frame.Alpha),
                };
                using var body = new SKPaint
                {
                    IsAntialias = true, TextSize = 12f, Typeface = WidgetKit.Typeface(),
                    Color = frame.Theme.SubTextColor.WithAlpha(frame.Alpha),
                };

                float y = 28f;
                canvas.DrawText($"Notchy Hub {typeof(StatusModule).Assembly.GetName().Version?.ToString(3)}", PadX, y, title);
                foreach (string line in m.Lines())
                {
                    y += LineH;
                    canvas.DrawText(line, PadX, y, body);
                }

                Button(canvas, TestBtn, "Testar cofre", frame, enabled: true);
                Button(canvas, DeleteBtn, "Apagar", frame, enabled: m._vaultHasTest);
            }
            finally { canvas.Restore(); }
        }

        private static void Button(SKCanvas canvas, SKRect r, string label, WidgetFrame frame, bool enabled)
        {
            byte a = (byte)(frame.Alpha * (enabled ? 1f : 0.4f));
            using var bg = new SKPaint { IsAntialias = true, Color = frame.Theme.TextColor.WithAlpha((byte)(a * 0.14f)) };
            using var fg = new SKPaint
            {
                IsAntialias = true, TextSize = 12f, TextAlign = SKTextAlign.Center,
                Typeface = WidgetKit.Typeface(TextWeight.SemiBold), Color = frame.Theme.TextColor.WithAlpha(a),
            };
            canvas.DrawRoundRect(r, 6f, 6f, bg);
            canvas.DrawText(label, r.MidX, r.MidY + 4f, fg);
        }

        // x/y are relative to the rect's top-left corner; map them back to layout space.
        public WidgetHit HitTest(float x, float y, SKRect rect)
        {
            float scale = Scale(rect);
            if (scale <= 0f) return WidgetHit.None;
            float lx = (x - rect.Width * 0.5f) / scale + LayoutW * 0.5f;
            float ly = (y - rect.Height * 0.5f) / scale + LayoutH * 0.5f;
            if (TestBtn.Contains(lx, ly)) return new WidgetHit("vault-test");
            if (DeleteBtn.Contains(lx, ly) && m._vaultHasTest) return new WidgetHit("vault-delete");
            return WidgetHit.None;
        }

        public void OnAction(string? action, float x, float y)
        {
            if (action == "vault-test") m.OpenVaultTest();
            else if (action == "vault-delete") m.DeleteVaultTest();
        }
    }
}
