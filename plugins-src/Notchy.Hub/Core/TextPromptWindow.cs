using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Notchy.Hub.Core;

/// <summary>
/// Small window with one visible text field (quick-add and the like). Enter or "OK" submits,
/// Esc closes (handled by the host). Ctrl+V pastes, Backspace deletes.
/// </summary>
internal sealed class TextPromptWindow
{
    private const float W = 460, H = 170;
    private static readonly SKRect FieldRect = new(20, 70, W - 20, 106);
    private static readonly SKRect OkRect = new(W - 196, 122, W - 112, 154);
    private static readonly SKRect CancelRect = new(W - 104, 122, W - 20, 154);
    private readonly int _maxLen;

    private readonly string _title, _hint, _placeholder, _okLabel;
    private readonly Action<string> _submit;
    private readonly System.Text.StringBuilder _text = new();
    private IPluginWindow? _win;
    private bool _finished;

    private TextPromptWindow(string title, string hint, string placeholder, string okLabel, Action<string> submit, int maxLength)
    {
        _title = title; _hint = hint; _placeholder = placeholder; _okLabel = okLabel; _submit = submit; _maxLen = maxLength;
    }

    public static void Show(IPluginHost host, string title, string hint, string placeholder, string okLabel, Action<string> submit, int maxLength = 500)
    {
        var w = new TextPromptWindow(title, hint, placeholder, okLabel, submit, maxLength);
        w._win = host.CreateWindow("Notchy · " + title, (int)W, (int)H);
        w._win.SetDraw(w.Draw);
        w._win.SetMouse(w.OnDown, null, null);
        w._win.SetKey(w.OnKey);
    }

    private void OnKey(char c)
    {
        switch (c)
        {
            case '\b': if (_text.Length > 0) _text.Length--; break;
            case '\r': Submit(); return;
            case '\u0016':
                foreach (char ch in (ClipboardText.Read() ?? "").ReplaceLineEndings(" ").Replace('\t', ' '))
                    if (!char.IsControl(ch) && _text.Length < _maxLen) _text.Append(ch);
                break;
            default:
                if (!char.IsControl(c) && _text.Length < _maxLen) _text.Append(c);
                break;
        }
        _win?.RequestRedraw();
    }

    private void OnDown(float x, float y)
    {
        if (OkRect.Contains(x, y)) Submit();
        else if (CancelRect.Contains(x, y)) Close();
    }

    private void Submit()
    {
        string value = _text.ToString().Trim();
        if (value.Length == 0 || _finished) return;
        Close();
        try { _submit(value); } catch (Exception ex) { HubLog.Warn($"prompt submit: {ex.Message}"); }
    }

    private void Close()
    {
        if (_finished) return;
        _finished = true;
        try { _win?.Close(); } catch { }
    }

    private void Draw(SKCanvas canvas, int width, int height)
    {
        canvas.Clear(Ui.Background);
        using var title = Ui.TextPaint(15f, SKColors.White, TextWeight.SemiBold);
        using var sub = Ui.TextPaint(12f, Ui.Sub);
        canvas.DrawText(_title, 20, 32, title);
        canvas.DrawText(_hint, 20, 54, sub);
        Ui.Field(canvas, FieldRect, _text.ToString(), _placeholder, focused: true);
        Ui.Button(canvas, OkRect, _okLabel, _text.Length > 0, primary: true);
        Ui.Button(canvas, CancelRect, "Cancelar", true, primary: false);
    }
}
