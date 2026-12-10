using System.Net;
using System.Net.Http.Headers;
using System.Text;
using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.HomeAssistant;

/// <summary>
/// "Conexão" window: Home Assistant URL and long-lived access token. "Testar e salvar" calls
/// <c>GET /api/</c> with the token and saves only if HA answers 200. The token is masked, goes to
/// Credential Manager and is wiped from this window's memory when it closes. Leaving the token
/// field empty keeps the saved one. Keys: Tab switches fields, Ctrl+V pastes, Enter saves, Esc closes.
/// </summary>
internal sealed class HaSetupWindow
{
    private const float W = 480, H = 268;
    private static readonly SKRect UrlRect = new(20, 82, W - 20, 114);
    private static readonly SKRect TokenRect = new(20, 150, W - 20, 182);
    private static readonly SKRect SaveRect = new(W - 248, 222, W - 112, 252);
    private static readonly SKRect CancelRect = new(W - 104, 222, W - 20, 252);

    private readonly HaModule _module;
    private readonly StringBuilder _url = new();
    private readonly char[] _token = new char[2048];
    private readonly bool _hasSavedToken;
    private int _tokenLen;
    private int _focus;   // 0 = URL, 1 = token
    private string _message = "";
    private SKColor _messageColor = Ui.Sub;
    private bool _testing, _finished;
    private IPluginWindow? _win;

    private HaSetupWindow(HaModule module)
    {
        _module = module;
        _url.Append(module.Context.Host.GetSetting(HaModule.UrlSetting, ""));
        _hasSavedToken = module.Context.Vault.Has(HaModule.ModuleKey, HaModule.TokenName);
        _focus = _url.Length == 0 ? 0 : 1;
    }

    public static void Show(HaModule module)
    {
        var w = new HaSetupWindow(module);
        w._win = module.Context.Host.CreateWindow("Notchy · Home Assistant", (int)W, (int)H);
        w._win.SetDraw(w.Draw);
        w._win.SetMouse(w.OnDown, null, null);
        w._win.SetKey(w.OnKey);
    }

    private void OnKey(char c)
    {
        if (_testing) return;
        switch (c)
        {
            case '\t': _focus = 1 - _focus; break;
            case '\r': _ = TestAndSaveAsync(); return;
            case '\b':
                if (_focus == 0) { if (_url.Length > 0) _url.Length--; }
                else if (_tokenLen > 0) _token[--_tokenLen] = '\0';
                break;
            case '\u0016': Paste(); break;   // Ctrl+V
            default:
                if (!char.IsControl(c)) Append(c);
                break;
        }
        _win?.RequestRedraw();
    }

    private void Append(char c)
    {
        if (_focus == 0) { if (_url.Length < 300) _url.Append(c); }
        else if (_tokenLen < _token.Length) _token[_tokenLen++] = c;
    }

    private void Paste()
    {
        string? text = ClipboardText.Read();
        if (string.IsNullOrEmpty(text)) return;
        foreach (char ch in text.Trim())
            if (!char.IsControl(ch)) Append(ch);
    }

    private void OnDown(float x, float y)
    {
        if (_testing) return;
        if (UrlRect.Contains(x, y)) _focus = 0;
        else if (TokenRect.Contains(x, y)) _focus = 1;
        else if (SaveRect.Contains(x, y)) { _ = TestAndSaveAsync(); return; }
        else if (CancelRect.Contains(x, y)) { Finish(); return; }
        _win?.RequestRedraw();
    }

    private async Task TestAndSaveAsync()
    {
        var baseUri = HaModule.NormalizeUrl(_url.ToString());
        if (baseUri == null) { Show("Endereço inválido. Ex.: http://192.168.1.50:8123", Ui.Bad); return; }
        string? token = _tokenLen > 0 ? new string(_token, 0, _tokenLen).Trim() : null;
        bool newToken = !string.IsNullOrEmpty(token);
        token ??= _module.Context.Vault.Read(HaModule.ModuleKey, HaModule.TokenName);
        if (string.IsNullOrEmpty(token)) { Show("Cole o token de acesso de longa duração.", Ui.Bad); return; }

        _testing = true;
        Show("Testando…", Ui.Sub);
        try
        {
            var (ok, message) = await ProbeAsync(_module.Context.Http, baseUri, token);
            if (!ok) { Show(message, Ui.Bad); return; }

            _module.Context.Host.SetSetting(HaModule.UrlSetting, baseUri.ToString());
            if (newToken && !_module.Context.Vault.Write(HaModule.ModuleKey, HaModule.TokenName, token))
            {
                Show("Conectou, mas não foi possível salvar o token.", Ui.Bad);
                return;
            }
            HubLog.Info($"[ha] settings saved (new token: {newToken})");
            _module.ConfigChanged();
            Show("Conectado. Configuração salva.", Ui.Good);
            await Task.Delay(900);
            Finish();
        }
        finally
        {
            token = null;
            _testing = false;
            _win?.RequestRedraw();
        }
    }

    /// <summary>GET /api/ with the token: 200 means URL and token are both right.</summary>
    internal static async Task<(bool Ok, string Message)> ProbeAsync(HttpClient http, Uri baseUri, string token)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "api/"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return res.StatusCode switch
            {
                HttpStatusCode.OK => (true, "ok"),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => (false, "Token recusado pelo Home Assistant."),
                HttpStatusCode.NotFound => (false, "Isso não parece um Home Assistant (404 em /api/)."),
                _ => (false, $"Resposta inesperada: HTTP {(int)res.StatusCode}."),
            };
        }
        catch (OperationCanceledException) { return (false, "Sem resposta em 10 s. Confira o endereço e a porta."); }
        catch (HttpRequestException ex) when (ex.InnerException is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound })
        {
            return (false, "Nome não encontrado. Tente o IP (ex.: http://192.168.1.50:8123).");
        }
        catch (HttpRequestException) { return (false, "Não foi possível conectar. Confira o endereço e a porta."); }
    }

    private void Show(string message, SKColor color)
    {
        _message = message;
        _messageColor = color;
        _win?.RequestRedraw();
    }

    private void Finish()
    {
        if (_finished) return;
        _finished = true;
        Array.Clear(_token);
        _tokenLen = 0;
        try { _win?.Close(); } catch { }
    }

    private void Draw(SKCanvas canvas, int width, int height)
    {
        canvas.Clear(Ui.Background);
        using var title = Ui.TextPaint(15f, SKColors.White, TextWeight.SemiBold);
        using var label = Ui.TextPaint(12f, Ui.Sub);
        using var msg = Ui.TextPaint(12f, _messageColor);

        canvas.DrawText("Conexão com o Home Assistant", 20, 32, title);
        canvas.DrawText("Endereço (ex.: http://192.168.1.50:8123)", 20, 74, label);
        Ui.Field(canvas, UrlRect, _url.ToString(), "http://", _focus == 0);
        canvas.DrawText("Token de acesso de longa duração (Perfil › Segurança no HA)", 20, 142, label);
        string masked = _tokenLen == 0 ? "" : new string('•', Math.Min(_tokenLen, 36)) + (_tokenLen > 36 ? $"  ({_tokenLen})" : "");
        Ui.Field(canvas, TokenRect, masked, _hasSavedToken ? "Token salvo · deixe vazio para manter" : "Cole com Ctrl+V", _focus == 1);

        if (_message.Length > 0) canvas.DrawText(_message, 20, 206, msg);

        Ui.Button(canvas, SaveRect, _testing ? "Testando…" : "Testar e salvar", !_testing, primary: true);
        Ui.Button(canvas, CancelRect, "Cancelar", !_testing, primary: false);
        using var foot = Ui.TextPaint(11f, Ui.Muted);
        canvas.DrawText("Token no Gerenciador de Credenciais", 20, 241, foot);
    }
}
