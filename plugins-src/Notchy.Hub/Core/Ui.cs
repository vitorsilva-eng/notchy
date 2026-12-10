using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Notchy.Hub.Core;

/// <summary>Drawing helpers shared by the Hub's small windows (dark, fixed palette).</summary>
internal static class Ui
{
    public static readonly SKColor Background = new(30, 30, 32);
    public static readonly SKColor Sub = new(170, 170, 176);
    public static readonly SKColor Muted = new(120, 120, 126);
    public static readonly SKColor Accent = new(120, 170, 240);
    public static readonly SKColor Good = new(110, 200, 140);
    public static readonly SKColor Warn = new(235, 180, 90);
    public static readonly SKColor Bad = new(235, 110, 100);

    public static SKPaint TextPaint(float size, SKColor color, TextWeight weight = TextWeight.Normal, SKTextAlign align = SKTextAlign.Left)
        => new() { IsAntialias = true, TextSize = size, Color = color, Typeface = WidgetKit.Typeface(weight), TextAlign = align };

    public static void Button(SKCanvas canvas, SKRect r, string label, bool enabled, bool primary)
    {
        using var bg = new SKPaint { IsAntialias = true, Color = primary && enabled ? Accent : new SKColor(58, 58, 64) };
        using var fg = TextPaint(13f, !enabled ? Muted : primary ? new SKColor(20, 24, 32) : SKColors.White, TextWeight.SemiBold, SKTextAlign.Center);
        canvas.DrawRoundRect(r, 6, 6, bg);
        canvas.DrawText(label, r.MidX, r.MidY + 4.5f, fg);
    }

    public static void Field(SKCanvas canvas, SKRect r, string text, string placeholder, bool focused)
    {
        using var box = new SKPaint { IsAntialias = true, Color = new SKColor(48, 48, 52) };
        using var border = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = focused ? 1.5f : 1f,
            Color = focused ? Accent : new SKColor(90, 90, 98),
        };
        canvas.DrawRoundRect(r, 6, 6, box);
        canvas.DrawRoundRect(r, 6, 6, border);
        using var paint = TextPaint(14f, text.Length == 0 ? Sub : SKColors.White);
        string shown = text.Length == 0 ? placeholder : Ellipsize(text, paint, r.Width - 20, fromStart: true);
        canvas.DrawText(shown, r.Left + 10, r.MidY + 5, paint);
        if (focused)
        {
            float caretX = r.Left + 10 + (text.Length == 0 ? 0 : paint.MeasureText(shown)) + 1;
            using var caret = new SKPaint { Color = SKColors.White, StrokeWidth = 1.2f };
            canvas.DrawLine(caretX, r.MidY - 8, caretX, r.MidY + 8, caret);
        }
    }

    /// <summary>Cuts text to fit <paramref name="maxWidth"/> with "…" (at the start when the end matters, e.g. while typing).</summary>
    public static string Ellipsize(string text, SKPaint paint, float maxWidth, bool fromStart = false)
    {
        if (paint.MeasureText(text) <= maxWidth) return text;
        const string dots = "…";
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            string candidate = fromStart ? dots + text[^mid..] : text[..mid] + dots;
            if (paint.MeasureText(candidate) <= maxWidth) lo = mid; else hi = mid - 1;
        }
        return fromStart ? dots + text[^lo..] : text[..lo] + dots;
    }
}
