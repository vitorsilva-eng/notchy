using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using Notchy.Hub.Modules.HomeAssistant;
using SkiaSharp;

namespace Notchy.Hub.Modules.Focus;

/// <summary>
/// Picks what Home Assistant does when focus starts ("Início": switch on, or run a scene/script)
/// and ends ("Fim": switch off, or run a scene/script). One GET /api/states lists the supported
/// entities, scenes and scripts first; click again to clear. Saved at once.
/// </summary>
internal sealed class FocusScenesWindow
{
    private const float W = 520, H = 520, RowH = 34f, ListTop = 92f;
    private const int PageSize = 11;
    private static readonly SKRect PrevRect = new(20, H - 50, 64, H - 20);
    private static readonly SKRect NextRect = new(70, H - 50, 114, H - 20);
    private static readonly SKRect CloseRect = new(W - 104, H - 50, W - 20, H - 20);
    private const float StartX = W - 182, EndX = W - 100, SlotW = 74f;

    private readonly FocusModule _module;
    private IReadOnlyList<HaEntity> _items = [];
    private string _start, _end;
    private int _page;
    private string _status = "Carregando…";
    private IPluginWindow? _win;

    private FocusScenesWindow(FocusModule module)
    {
        _module = module;
        _start = module.Context.Host.GetSetting(FocusModule.SceneStartSetting, "");
        _end = module.Context.Host.GetSetting(FocusModule.SceneEndSetting, "");
    }

    public static void Show(FocusModule module)
    {
        var w = new FocusScenesWindow(module);
        w._win = module.Context.Host.CreateWindow("Notchy · casa no foco", (int)W, (int)H);
        w._win.SetDraw(w.Draw);
        w._win.SetMouse(w.OnDown, null, null);
        _ = w.LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            if (!HaRest.IsConfigured(_module.Context))
            {
                _status = "Configure o Home Assistant primeiro (módulo Home Assistant → Conexão).";
                return;
            }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var all = await HaRest.GetStatesAsync(_module.Context, HaDomains.Supported, cts.Token);
            _items = all.OrderBy(e => HaDomains.DomainOf(e.Id) is "scene" or "script" ? 0 : 1).ToList();   // stable: keeps the name order
            _status = _items.Count == 0 ? "Nada compatível no Home Assistant." : Summary();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            _status = "Não foi possível ler o Home Assistant.";
            HubLog.Warn($"[focus] scene list failed: {ex.GetType().Name}");
        }
        finally { _win?.RequestRedraw(); }
    }

    private string Summary()
    {
        string Name(string id) => id.Length == 0 ? "nenhuma" : _items.FirstOrDefault(e => e.Id == id)?.Name ?? id;
        return $"Início: {Name(_start)} · Fim: {Name(_end)}";
    }

    private int PageCount => Math.Max(1, (_items.Count + PageSize - 1) / PageSize);

    private void OnDown(float x, float y)
    {
        if (CloseRect.Contains(x, y)) { _win?.Close(); return; }
        if (PrevRect.Contains(x, y) && _page > 0) _page--;
        else if (NextRect.Contains(x, y) && _page < PageCount - 1) _page++;
        else if (y >= ListTop && y < ListTop + PageSize * RowH)
        {
            int index = _page * PageSize + (int)((y - ListTop) / RowH);
            if (index < _items.Count)
            {
                string id = _items[index].Id;
                if (x >= StartX && x < StartX + SlotW) Set(FocusModule.SceneStartSetting, ref _start, id);
                else if (x >= EndX && x < EndX + SlotW) Set(FocusModule.SceneEndSetting, ref _end, id);
            }
        }
        _win?.RequestRedraw();
    }

    private void Set(string key, ref string slot, string id)
    {
        slot = slot == id ? "" : id;
        _module.Context.Host.SetSetting(key, slot);
        _status = Summary();
    }

    private void Draw(SKCanvas canvas, int width, int height)
    {
        canvas.Clear(Ui.Background);
        using var title = Ui.TextPaint(15f, SKColors.White, TextWeight.SemiBold);
        using var sub = Ui.TextPaint(12f, Ui.Sub);
        canvas.DrawText("Casa no foco", 20, 32, title);
        canvas.DrawText("Início liga (ou roda a cena); Fim desliga (ou roda a cena).", 20, 54, sub);
        canvas.DrawText(_status, 20, 78, sub);

        using var name = Ui.TextPaint(13f, SKColors.White);
        using var band = new SKPaint { IsAntialias = true, Color = new SKColor(255, 255, 255, 10) };
        int first = _page * PageSize;
        for (int i = 0; i < PageSize && first + i < _items.Count; i++)
        {
            var e = _items[first + i];
            float top = ListTop + i * RowH, mid = top + RowH / 2f;
            if (i % 2 == 0) canvas.DrawRoundRect(new SKRect(20, top, W - 20, top + RowH), 6, 6, band);
            string kind = e.Domain switch
            {
                "scene" => "Cena", "script" => "Script", "light" => "Luz", "switch" => "Tomada", "fan" => "Ventilador",
                "cover" => "Persiana", "input_boolean" => "Ajuda", _ => "Botão",
            };
            canvas.DrawText(Ui.Ellipsize($"{e.Name}  ·  {kind}", name, StartX - 40), 30, mid + 4.5f, name);
            Slot(canvas, new SKRect(StartX, mid - 12, StartX + SlotW, mid + 12), "Início", _start == e.Id);
            Slot(canvas, new SKRect(EndX, mid - 12, EndX + SlotW, mid + 12), "Fim", _end == e.Id);
        }

        Ui.Button(canvas, PrevRect, "‹", _page > 0, primary: false);
        Ui.Button(canvas, NextRect, "›", _page < PageCount - 1, primary: false);
        canvas.DrawText($"Página {_page + 1} de {PageCount}", 124, H - 30, sub);
        Ui.Button(canvas, CloseRect, "Fechar", true, primary: true);
    }

    private static void Slot(SKCanvas canvas, SKRect r, string label, bool on)
    {
        using var bg = new SKPaint { IsAntialias = true, Color = on ? Ui.Accent : new SKColor(58, 58, 64) };
        using var fg = Ui.TextPaint(12f, on ? new SKColor(20, 24, 32) : Ui.Sub, TextWeight.SemiBold, SKTextAlign.Center);
        canvas.DrawRoundRect(r, 6, 6, bg);
        canvas.DrawText(label, r.MidX, r.MidY + 4.2f, fg);
    }
}
