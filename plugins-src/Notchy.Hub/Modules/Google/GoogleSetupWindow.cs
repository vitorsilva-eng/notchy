using System.Text;
using System.Text.Json;
using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.Google;

/// <summary>
/// "Cliente Google" window: the OAuth client ID and secret of a "Desktop app" client from the
/// user's own Google Cloud project. Pasting the whole JSON file Google offers for download fills
/// both fields. "Salvar e entrar" stores them in Credential Manager and opens the Google sign-in.
/// Keys: Tab switches fields, Ctrl+V pastes, Enter saves, Esc closes.
/// </summary>
internal sealed class GoogleSetupWindow
{
    private const float W = 500, H = 280;
    private static readonly SKRect IdRect = new(20, 92, W - 20, 124);
    private static readonly SKRect SecretRect = new(20, 160, W - 20, 192);
    private static readonly SKRect SaveRect = new(W - 248, 232, W - 112, 262);
    private static readonly SKRect CancelRect = new(W - 104, 232, W - 20, 262);

    private readonly GoogleAuth _auth;
    private readonly StringBuilder _id = new();
    private readonly char[] _secret = new char[512];
    private int _secretLen;
    private int _focus;
    private string _message = "";
    private SKColor _messageColor = Ui.Sub;
    private bool _finished;
    private IPluginWindow? _win;

    private GoogleSetupWindow(GoogleAuth auth) => _auth = auth;

    public static void Show(IPluginHost host, GoogleAuth auth)
    {
        var w = new GoogleSetupWindow(auth);
        w._win = host.CreateWindow("Notchy · Google", (int)W, (int)H);
        w._win.SetDraw(w.Draw);
        w._win.SetMouse(w.OnDown, null, null);
        w._win.SetKey(w.OnKey);
    }

    private void OnKey(char c)
    {
        switch (c)
        {
            case '\t': _focus = 1 - _focus; break;
            case '\r': Save(); return;
            case '\b':
                if (_focus == 0) { if (_id.Length > 0) _id.Length--; }
                else if (_secretLen > 0) _secret[--_secretLen] = '\0';
                break;
            case '\u0016': Paste(); break;
            default: if (!char.IsControl(c)) Append(c); break;
        }
        _win?.RequestRedraw();
    }

    private void Append(char c)
    {
        if (_focus == 0) { if (_id.Length < 200) _id.Append(c); }
        else if (_secretLen < _secret.Length) _secret[_secretLen++] = c;
    }

    private void Paste()
    {
        string? text = ClipboardText.Read()?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        if (text.StartsWith('{') && TryParseClientJson(text, out var id, out var secret))
        {
            _id.Clear().Append(id);
            Array.Clear(_secret);
            secret.CopyTo(0, _secret, 0, Math.Min(secret.Length, _secret.Length));
            _secretLen = Math.Min(secret.Length, _secret.Length);
            Show("Arquivo do cliente reconhecido.", Ui.Good);
            return;
        }
        foreach (char ch in text) if (!char.IsControl(ch)) Append(ch);
    }

    /// <summary>The "client_secret_….json" file: {"installed":{"client_id":…,"client_secret":…}}.</summary>
    internal static bool TryParseClientJson(string json, out string id, out string secret)
    {
        id = secret = "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var node = root.TryGetProperty("installed", out var inst) ? inst : root.TryGetProperty("web", out var web) ? web : root;
            id = node.GetProperty("client_id").GetString() ?? "";
            secret = node.GetProperty("client_secret").GetString() ?? "";
            return id.Length > 0 && secret.Length > 0;
        }
        catch { return false; }
    }

    private void OnDown(float x, float y)
    {
        if (IdRect.Contains(x, y)) _focus = 0;
        else if (SecretRect.Contains(x, y)) _focus = 1;
        else if (SaveRect.Contains(x, y)) { Save(); return; }
        else if (CancelRect.Contains(x, y)) { Finish(); return; }
        _win?.RequestRedraw();
    }

    private void Save()
    {
        string id = _id.ToString().Trim();
        string secret = new string(_secret, 0, _secretLen).Trim();
        if (!id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal)) { Show("O ID do cliente termina em .apps.googleusercontent.com", Ui.Bad); return; }
        if (secret.Length == 0) { Show("Cole a chave secreta do cliente.", Ui.Bad); return; }
        if (!_auth.SaveClient(id, secret)) { Show("Não foi possível salvar.", Ui.Bad); return; }
        HubLog.Info("[google] OAuth client saved");
        Finish();
        _auth.StartSignIn();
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
        Array.Clear(_secret);
        _secretLen = 0;
        try { _win?.Close(); } catch { }
    }

    private void Draw(SKCanvas canvas, int width, int height)
    {
        canvas.Clear(Ui.Background);
        using var title = Ui.TextPaint(15f, SKColors.White, TextWeight.SemiBold);
        using var label = Ui.TextPaint(12f, Ui.Sub);
        using var msg = Ui.TextPaint(12f, _messageColor);
        canvas.DrawText("Cliente OAuth do Google", 20, 32, title);
        canvas.DrawText("Google Cloud › APIs e serviços › Credenciais › cliente \"App para computador\".", 20, 54, label);
        canvas.DrawText("Dica: cole o JSON baixado no primeiro campo para preencher os dois.", 20, 72, label);
        Ui.Field(canvas, IdRect, _id.ToString(), "ID do cliente (…apps.googleusercontent.com)", _focus == 0);
        canvas.DrawText("Chave secreta do cliente", 20, 152, label);
        string masked = _secretLen == 0 ? "" : new string('•', Math.Min(_secretLen, 36));
        Ui.Field(canvas, SecretRect, masked, "Cole com Ctrl+V", _focus == 1);
        if (_message.Length > 0) canvas.DrawText(_message, 20, 216, msg);
        Ui.Button(canvas, SaveRect, "Salvar e entrar", true, primary: true);
        Ui.Button(canvas, CancelRect, "Cancelar", true, primary: false);
        using var foot = Ui.TextPaint(11f, Ui.Muted);
        canvas.DrawText("Guardado no Gerenciador de Credenciais", 20, 251, foot);
    }
}
