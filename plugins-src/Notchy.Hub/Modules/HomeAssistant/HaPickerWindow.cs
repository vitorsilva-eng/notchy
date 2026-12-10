using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.HomeAssistant;

/// <summary>
/// "Entidades" window: one <c>GET /api/states</c> when it opens (nothing stays subscribed), shows
/// the lights, switches, fans, covers, scenes, scripts and buttons, and pins up to
/// <see cref="HaModule.MaxPins"/> of them. Typing filters by name or id; ‹ › change page.
/// Each click saves at once, so closing the window (Esc, ×, "Fechar") never loses a choice.
/// </summary>
internal sealed class HaPickerWindow
{
    private const float W = 540, H = 600, RowH = 34f, ListTop = 120f;
    private const int PageSize = 12;
    private static readonly SKRect FilterRect = new(20, 66, W - 20, 98);
    private static readonly SKRect PrevRect = new(20, H - 50, 64, H - 20);
    private static readonly SKRect NextRect = new(70, H - 50, 114, H - 20);
    private static readonly SKRect CloseRect = new(W - 104, H - 50, W - 20, H - 20);

    private readonly HaModule _module;
    private readonly StringBuilder _filter = new();
    private readonly List<string> _pins;
    private IReadOnlyList<HaEntity> _all = [];
    private IReadOnlyList<HaEntity> _view = [];
    private int _page;
    private string _status = "Carregando…";
    private bool _loaded;
    private IPluginWindow? _win;

    private HaPickerWindow(HaModule module)
    {
        _module = module;
        _pins = module.Pins.ToList();
    }

    public static void Show(HaModule module)
    {
        var w = new HaPickerWindow(module);
        w._win = module.Context.Host.CreateWindow("Notchy · entidades do Home Assistant", (int)W, (int)H);
        w._win.SetDraw(w.Draw);
        w._win.SetMouse(w.OnDown, null, null);
        w._win.SetKey(w.OnKey);
        _ = w.LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var baseUri = _module.ReadBaseUri();
            string? token = _module.Context.Vault.Read(HaModule.ModuleKey, HaModule.TokenName);
            if (baseUri == null || string.IsNullOrEmpty(token)) { _status = "Configure a conexão primeiro."; return; }

            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "api/states"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            token = null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var res = await _module.Context.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode) { _status = $"O Home Assistant respondeu HTTP {(int)res.StatusCode}."; return; }

            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, default, cts.Token);
            var list = new List<HaEntity>();
            int total = 0;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                total++;
                string? id = item.TryGetProperty("entity_id", out var idEl) ? idEl.GetString() : null;
                if (id == null || !HaDomains.Supported(id)) continue;
                string state = item.TryGetProperty("state", out var s) ? s.ToString() : "";
                string name = item.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object
                              && attrs.TryGetProperty("friendly_name", out var fn) && fn.ValueKind == JsonValueKind.String
                    ? fn.GetString() ?? id
                    : id;
                list.Add(new HaEntity(id, name, state));
            }
            list.Sort((a, b) =>
            {
                int d = string.CompareOrdinal(a.Domain, b.Domain);
                return d != 0 ? d : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            });
            _all = list;
            _loaded = true;
            HubLog.Info($"[ha] picker loaded {list.Count} of {total} entities");
            ApplyFilter();
        }
        catch (OperationCanceledException) { _status = "Sem resposta do Home Assistant."; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            _status = "Não foi possível ler as entidades.";
            HubLog.Warn($"[ha] picker load failed: {ex.GetType().Name}");
        }
        finally { _win?.RequestRedraw(); }
    }

    private void ApplyFilter()
    {
        string f = _filter.ToString().Trim();
        _view = f.Length == 0
            ? _all
            : _all.Where(e => e.Name.Contains(f, StringComparison.CurrentCultureIgnoreCase)
                              || e.Id.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
        _page = Math.Clamp(_page, 0, Math.Max(0, PageCount - 1));
        if (_loaded) _status = $"{_view.Count} entidades · {_pins.Count} de {HaModule.MaxPins} fixadas";
    }

    private int PageCount => Math.Max(1, (_view.Count + PageSize - 1) / PageSize);

    private void OnKey(char c)
    {
        switch (c)
        {
            case '\b': if (_filter.Length > 0) _filter.Length--; break;
            case '\u0016':
                if (ClipboardText.Read() is { } text) _filter.Append(text.Trim().ReplaceLineEndings(" "));
                break;
            case '\r': case '\t': return;
            default:
                if (!char.IsControl(c) && _filter.Length < 60) _filter.Append(c);
                break;
        }
        _page = 0;
        ApplyFilter();
        _win?.RequestRedraw();
    }

    private void OnDown(float x, float y)
    {
        if (CloseRect.Contains(x, y)) { _win?.Close(); return; }
        if (PrevRect.Contains(x, y) && _page > 0) _page--;
        else if (NextRect.Contains(x, y) && _page < PageCount - 1) _page++;
        else if (y >= ListTop && y < ListTop + PageSize * RowH && x >= 20 && x <= W - 20)
        {
            int index = _page * PageSize + (int)((y - ListTop) / RowH);
            if (index < _view.Count) TogglePin(_view[index].Id);
        }
        _win?.RequestRedraw();
    }

    private void TogglePin(string id)
    {
        if (!_pins.Remove(id))
        {
            if (_pins.Count >= HaModule.MaxPins) { _status = $"Limite de {HaModule.MaxPins} entidades. Desmarque uma antes."; return; }
            _pins.Add(id);
        }
        _module.SetPins(_pins);
        ApplyFilter();
    }

    private void Draw(SKCanvas canvas, int width, int height)
    {
        canvas.Clear(Ui.Background);
        using var title = Ui.TextPaint(15f, SKColors.White, TextWeight.SemiBold);
        using var sub = Ui.TextPaint(12f, Ui.Sub);
        canvas.DrawText("Entidades na ilha", 20, 32, title);
        canvas.DrawText($"Clique para fixar (até {HaModule.MaxPins}). Digite para filtrar.", 20, 54, sub);
        Ui.Field(canvas, FilterRect, _filter.ToString(), "Filtrar por nome ou id", focused: true);

        using var name = Ui.TextPaint(13f, SKColors.White);
        using var idPaint = Ui.TextPaint(11f, Ui.Muted, align: SKTextAlign.Right);
        using var hover = new SKPaint { IsAntialias = true, Color = new SKColor(255, 255, 255, 10) };
        using var box = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f, Color = Ui.Sub };
        using var fill = new SKPaint { IsAntialias = true, Color = Ui.Accent };
        using var tick = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2f, Color = new SKColor(20, 24, 32), StrokeCap = SKStrokeCap.Round };

        int start = _page * PageSize;
        for (int i = 0; i < PageSize && start + i < _view.Count; i++)
        {
            var e = _view[start + i];
            float top = ListTop + i * RowH, mid = top + RowH / 2f;
            if (i % 2 == 0) canvas.DrawRoundRect(new SKRect(20, top, W - 20, top + RowH), 6, 6, hover);
            var cb = new SKRect(30, mid - 8, 46, mid + 8);
            bool pinned = _pins.Contains(e.Id);
            if (pinned)
            {
                canvas.DrawRoundRect(cb, 4, 4, fill);
                using var path = new SKPath();
                path.MoveTo(cb.Left + 3.5f, mid);
                path.LineTo(cb.Left + 7f, mid + 3.5f);
                path.LineTo(cb.Right - 3.5f, mid - 4f);
                canvas.DrawPath(path, tick);
            }
            else canvas.DrawRoundRect(cb, 4, 4, box);

            float idWidth = Math.Min(idPaint.MeasureText(e.Id), 190f);
            canvas.DrawText(Ui.Ellipsize(e.Name, name, W - 20 - 56 - idWidth - 24), 56, mid + 4.5f, name);
            canvas.DrawText(Ui.Ellipsize(e.Id, idPaint, 190f), W - 30, mid + 4f, idPaint);
        }

        using var status = Ui.TextPaint(12f, Ui.Sub);
        canvas.DrawText(_status, 20, H - 62, status);
        Ui.Button(canvas, PrevRect, "‹", _page > 0, primary: false);
        Ui.Button(canvas, NextRect, "›", _page < PageCount - 1, primary: false);
        canvas.DrawText($"Página {_page + 1} de {PageCount}", 124, H - 30, sub);
        Ui.Button(canvas, CloseRect, "Fechar", true, primary: true);
    }
}
