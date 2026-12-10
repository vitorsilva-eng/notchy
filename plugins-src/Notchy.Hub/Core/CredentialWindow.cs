using System.Runtime.InteropServices;
using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Notchy.Hub.Core;

/// <summary>
/// Small window for typing or pasting a secret (API key, token). The text is masked, goes straight
/// to <see cref="TokenVault"/> on "Salvar" and is wiped from memory when the window closes.
/// Keys: Ctrl+V pastes, Backspace deletes, Enter saves, Esc closes (handled by the host).
/// </summary>
internal sealed class CredentialWindow
{
    private const float W = 440, H = 190;
    private static readonly SKRect FieldRect = new(20, 76, W - 20, 112);
    private static readonly SKRect SaveRect = new(W - 196, 134, W - 112, 166);
    private static readonly SKRect CancelRect = new(W - 104, 134, W - 20, 166);

    private readonly NotchyContext _ctx;
    private readonly string _module, _name, _title, _hint;
    private readonly Action<bool>? _done;
    private readonly char[] _buf = new char[1024];
    private int _len;
    private IPluginWindow? _win;
    private bool _finished;

    private CredentialWindow(NotchyContext ctx, string module, string name, string title, string hint, Action<bool>? done)
    {
        _ctx = ctx; _module = module; _name = name; _title = title; _hint = hint; _done = done;
    }

    /// <summary>Opens the window. <paramref name="done"/> gets true when a secret was saved.</summary>
    public static void Show(NotchyContext ctx, string module, string name, string title, string hint, Action<bool>? done = null)
    {
        var w = new CredentialWindow(ctx, module, name, title, hint, done);
        w._win = ctx.Host.CreateWindow("Notchy · " + title, (int)W, (int)H);
        w._win.SetDraw(w.Draw);
        w._win.SetMouse(w.OnDown, null, null);
        w._win.SetKey(w.OnKey);
    }

    private void OnKey(char c)
    {
        switch (c)
        {
            case '\b': if (_len > 0) _buf[--_len] = '\0'; break;
            case '\r': Save(); return;
            case '\u0016': Paste(); break;                      // Ctrl+V
            default:
                if (!char.IsControl(c) && _len < _buf.Length) _buf[_len++] = c;
                break;
        }
        _win?.RequestRedraw();
    }

    private void OnDown(float x, float y)
    {
        if (SaveRect.Contains(x, y)) Save();
        else if (CancelRect.Contains(x, y)) Finish(false);
    }

    private void Save()
    {
        string secret = new string(_buf, 0, _len).Trim();
        if (secret.Length == 0) return;
        bool ok = _ctx.Vault.Write(_module, _name, secret);
        HubLog.Info($"credential {_module}/{_name} {(ok ? "saved" : "NOT saved")}");
        Finish(ok);
    }

    private void Finish(bool saved)
    {
        if (_finished) return;
        _finished = true;
        Array.Clear(_buf);
        _len = 0;
        try { _win?.Close(); } catch { }
        try { _done?.Invoke(saved); } catch (Exception ex) { HubLog.Warn($"credential callback: {ex.Message}"); }
    }

    private void Paste()
    {
        string? text = ReadClipboardText();
        if (string.IsNullOrEmpty(text)) return;
        foreach (char ch in text)
        {
            if (char.IsControl(ch)) continue;
            if (_len >= _buf.Length) break;
            _buf[_len++] = ch;
        }
    }

    private void Draw(SKCanvas canvas, int width, int height)
    {
        canvas.Clear(new SKColor(30, 30, 32));
        using var title = new SKPaint { IsAntialias = true, TextSize = 15f, Color = SKColors.White, Typeface = WidgetKit.Typeface(TextWeight.SemiBold) };
        using var sub = new SKPaint { IsAntialias = true, TextSize = 12f, Color = new SKColor(170, 170, 176), Typeface = WidgetKit.Typeface() };
        using var box = new SKPaint { IsAntialias = true, Color = new SKColor(48, 48, 52) };
        using var border = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, Color = new SKColor(90, 90, 98) };
        using var text = new SKPaint { IsAntialias = true, TextSize = 14f, Color = SKColors.White, Typeface = WidgetKit.Typeface() };

        canvas.DrawText(_title, 20, 32, title);
        canvas.DrawText(_hint, 20, 56, sub);

        canvas.DrawRoundRect(FieldRect, 6, 6, box);
        canvas.DrawRoundRect(FieldRect, 6, 6, border);
        string shown = _len == 0 ? "" : new string('•', Math.Min(_len, 40)) + (_len > 40 ? $"  ({_len})" : "");
        if (_len == 0)
            canvas.DrawText("Cole com Ctrl+V ou digite", FieldRect.Left + 10, FieldRect.MidY + 5, sub);
        else
            canvas.DrawText(shown, FieldRect.Left + 10, FieldRect.MidY + 5, text);

        DrawButton(canvas, SaveRect, "Salvar", _len > 0, primary: true);
        DrawButton(canvas, CancelRect, "Cancelar", true, primary: false);

        canvas.DrawText("Guardado no Gerenciador de Credenciais do Windows", 20, 155, sub);
    }

    private static void DrawButton(SKCanvas canvas, SKRect r, string label, bool enabled, bool primary)
    {
        using var bg = new SKPaint { IsAntialias = true, Color = primary && enabled ? new SKColor(120, 170, 240) : new SKColor(58, 58, 64) };
        using var fg = new SKPaint
        {
            IsAntialias = true, TextSize = 13f, TextAlign = SKTextAlign.Center, Typeface = WidgetKit.Typeface(TextWeight.SemiBold),
            Color = !enabled ? new SKColor(120, 120, 126) : primary ? new SKColor(20, 24, 32) : SKColors.White,
        };
        canvas.DrawRoundRect(r, 6, 6, bg);
        canvas.DrawText(label, r.MidX, r.MidY + 4.5f, fg);
    }

    // ---- clipboard (text only) ----

    private const uint CF_UNICODETEXT = 13;

    private static string? ReadClipboardText()
    {
        if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    IntPtr h = GetClipboardData(CF_UNICODETEXT);
                    if (h == IntPtr.Zero) return null;
                    IntPtr p = GlobalLock(h);
                    if (p == IntPtr.Zero) return null;
                    try { return Marshal.PtrToStringUni(p); }
                    finally { GlobalUnlock(h); }
                }
                finally { CloseClipboard(); }
            }
            Thread.Sleep(20);   // another app holds the clipboard
        }
        return null;
    }

    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr h);
}
