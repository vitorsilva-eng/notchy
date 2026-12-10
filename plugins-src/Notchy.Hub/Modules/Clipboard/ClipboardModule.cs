using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.Clipboard;

/// <summary>
/// Clipboard history. The pill is a small clipboard glyph; the detail page lists recent text and
/// images. Click an item to copy it back (the page closes so you can paste), click the pin to keep
/// it past the 24 h expiry, × deletes it, "Limpar" removes everything not pinned.
/// Mouse wheel scrolls. Storage and privacy rules: <see cref="ClipStore"/>, <see cref="ClipboardListener"/>.
/// </summary>
internal sealed class ClipboardModule : INotchyModule
{
    internal const string ModuleKey = "clipboard";
    internal const string WidgetId = "dev.notchy.hub." + ModuleKey;

    private readonly NotchyContext _ctx;
    private readonly ClipStore _store;
    private readonly ClipboardListener _listener;
    private volatile bool _disposed;

    public ClipboardModule(NotchyContext ctx)
    {
        _ctx = ctx;
        _store = new ClipStore(ctx.DataDir);
        _store.ThumbnailReady += () => { if (!_disposed) _ctx.Host.RequestRedraw(); };
        _listener = new ClipboardListener(OnCopy);
        HubLog.Info($"[clip] watching the clipboard; {_store.Snapshot().Length} items kept");
    }

    public string Key => ModuleKey;
    public TimeSpan PollInterval => TimeSpan.Zero;
    public bool IsConfigured => true;
    public IAutoWidthWidget CreateWidget() => new Widget(this);
    public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;

    private void OnCopy(ClipContent content)
    {
        if (_disposed) { content.Image?.Dispose(); return; }
        _store.Add(content);
        _ctx.Host.RequestRedraw();
    }

    private void CopyBack(ClipItem item)
    {
        bool ok;
        if (item.Text != null) ok = ClipboardWriter.SetText(item.Text);
        else
        {
            using var bmp = _store.LoadImage(item);
            ok = bmp != null && ClipboardWriter.SetImage(bmp);
        }
        if (!ok) { HubLog.Warn("[clip] copy back failed"); return; }
        _ctx.Host.CloseDetailPage();
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _listener.Dispose();
        _store.Dispose();
        return ValueTask.CompletedTask;
    }

    private static string Age(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d < TimeSpan.FromMinutes(1)) return "agora";
        if (d < TimeSpan.FromHours(1)) return $"{(int)d.TotalMinutes} min";
        if (d < TimeSpan.FromDays(1)) return $"{(int)d.TotalHours} h";
        return utc.ToLocalTime().ToString("dd/MM");
    }

    // ---- collapsed pill ----

    private sealed class Widget(ClipboardModule m) : IAutoWidthWidget
    {
        private IPluginHost? _host;

        public string Id => WidgetId;
        public string DisplayName => "Área de transferência";
        public IDetailPage? DetailPage { get; } = new Detail(m);

        public Box? Layout(float availableHeight) => WidgetKit.Row(WidgetKit.Icon(12f));

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            var c = WidgetKit.ContentRect(rect);
            float cy = c.MidY + frame.TextOffsetY, x = c.Left;
            using var p = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, StrokeJoin = SKStrokeJoin.Round,
                Color = frame.Theme.TextColor.WithAlpha(frame.Alpha),
            };
            canvas.DrawRoundRect(new SKRect(x + 0.5f, cy - 5.5f, x + 11.5f, cy + 6.5f), 2f, 2f, p);
            canvas.DrawRoundRect(new SKRect(x + 3.5f, cy - 7f, x + 8.5f, cy - 4f), 1f, 1f, p);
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

    private sealed class Detail(ClipboardModule m) : IDetailPage
    {
        private const float LayoutW = 380f, PadX = 14f, Top = 40f, RowH = 46f, Gap = 4f;
        private const int Visible = 5;
        private const float LayoutH = Top + Visible * (RowH + Gap) + 8f;
        private static readonly SKRect ClearBtn = new(LayoutW - PadX - 64, 12, LayoutW - PadX, 34);
        private int _scroll;
        private ClipItem[] _shown = [];

        public float MeasureWidth() => LayoutW;
        public float MeasureHeight() => LayoutH;
        public bool WantsWheel => true;

        private static float Scale(SKRect rect) => Math.Min(Math.Min(rect.Width / LayoutW, rect.Height / LayoutH), 1f);

        private static SKRect RowRect(int i) => new(PadX, Top + i * (RowH + Gap), LayoutW - PadX, Top + i * (RowH + Gap) + RowH);
        private static SKRect PinRect(SKRect row) => new(row.Right - 30, row.Top + 8, row.Right - 6, row.Bottom - 8);
        private static SKRect DelRect(SKRect row) => new(row.Right - 58, row.Top + 8, row.Right - 34, row.Bottom - 8);

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            float scale = Scale(rect);
            canvas.Save();
            canvas.Translate(rect.MidX, rect.MidY);
            canvas.Scale(scale);
            canvas.Translate(-LayoutW * 0.5f, -LayoutH * 0.5f);
            try { DrawContent(canvas, frame); }
            finally { canvas.Restore(); }
        }

        private void DrawContent(SKCanvas canvas, WidgetFrame frame)
        {
            byte a = frame.Alpha;
            var text = frame.Theme.TextColor;
            var sub = frame.Theme.SubTextColor;
            var items = m._store.Snapshot();
            _scroll = Math.Clamp(_scroll, 0, Math.Max(0, items.Length - Visible));
            _shown = items.Skip(_scroll).Take(Visible).ToArray();

            using var title = Ui.TextPaint(13.5f, text.WithAlpha(a), TextWeight.SemiBold);
            using var small = Ui.TextPaint(11f, sub.WithAlpha(a));
            canvas.DrawText("Área de transferência", PadX, 27f, title);
            if (items.Length > 0)
                canvas.DrawText($"{items.Length}", PadX + title.MeasureText("Área de transferência") + 8f, 27f, small);
            Button(canvas, ClearBtn, "Limpar", frame, items.Any(i => !i.Pinned));

            if (items.Length == 0)
            {
                using var body = Ui.TextPaint(12f, sub.WithAlpha(a));
                canvas.DrawText("Nada copiado ainda. Itens somem após 24 h, exceto fixados.", PadX, Top + 26f, body);
                return;
            }

            using var rowBg = new SKPaint { IsAntialias = true, Color = text.WithAlpha((byte)(a * 0.07f)) };
            using var line = Ui.TextPaint(12.5f, text.WithAlpha(a));
            for (int i = 0; i < _shown.Length; i++)
            {
                var item = _shown[i];
                var r = RowRect(i);
                canvas.DrawRoundRect(r, 8f, 8f, rowBg);
                float textLeft = r.Left + 10f;
                if (item.ImageFile != null)
                {
                    var thumbRect = new SKRect(r.Left + 6, r.Top + 5, r.Left + 6 + 52, r.Bottom - 5);
                    var thumb = m._store.Thumbnail(item);
                    if (thumb != null)
                    {
                        float s = Math.Min(thumbRect.Width / thumb.Width, thumbRect.Height / thumb.Height);
                        var dst = SKRect.Create(thumbRect.MidX - thumb.Width * s / 2, thumbRect.MidY - thumb.Height * s / 2, thumb.Width * s, thumb.Height * s);
                        using var ip = new SKPaint { FilterQuality = SKFilterQuality.Medium, Color = SKColors.White.WithAlpha(a) };
                        canvas.DrawImage(thumb, dst, ip);
                    }
                    textLeft = thumbRect.Right + 10f;
                    canvas.DrawText($"Imagem {item.Width}×{item.Height}", textLeft, r.Top + 20f, line);
                }
                else
                {
                    string oneLine = item.Text!.ReplaceLineEndings(" ").Trim();
                    canvas.DrawText(Ui.Ellipsize(oneLine, line, r.Width - 80f), textLeft, r.Top + 20f, line);
                }
                canvas.DrawText(Age(item.CapturedUtc) + (item.Pinned ? " · fixado" : ""), textLeft, r.Top + 36f, small);
                DrawPin(canvas, PinRect(r), item.Pinned, frame);
                DrawDelete(canvas, DelRect(r), frame);
            }

            if (items.Length > Visible)
            {
                float trackH = Visible * (RowH + Gap) - Gap;
                float thumbH = Math.Max(18f, trackH * Visible / items.Length);
                float y = Top + (trackH - thumbH) * _scroll / Math.Max(1, items.Length - Visible);
                using var bar = new SKPaint { IsAntialias = true, Color = text.WithAlpha((byte)(a * 0.25f)) };
                canvas.DrawRoundRect(new SKRect(LayoutW - 6f, y, LayoutW - 3f, y + thumbH), 1.5f, 1.5f, bar);
            }
        }

        private static void DrawPin(SKCanvas canvas, SKRect r, bool pinned, WidgetFrame frame)
        {
            byte a = (byte)(frame.Alpha * (pinned ? 1f : 0.45f));
            using var p = new SKPaint
            {
                IsAntialias = true, StrokeWidth = 1.4f, Color = (pinned ? Ui.Accent : frame.Theme.TextColor).WithAlpha(a),
                Style = pinned ? SKPaintStyle.Fill : SKPaintStyle.Stroke, StrokeJoin = SKStrokeJoin.Round,
            };
            float cx = r.MidX, cy = r.MidY;
            using var path = new SKPath();   // a simple pushpin head
            path.MoveTo(cx - 4, cy - 7);
            path.LineTo(cx + 4, cy - 7);
            path.LineTo(cx + 3, cy - 1);
            path.LineTo(cx + 6, cy + 2);
            path.LineTo(cx - 6, cy + 2);
            path.LineTo(cx - 3, cy - 1);
            path.Close();
            canvas.DrawPath(path, p);
            p.Style = SKPaintStyle.Stroke;
            canvas.DrawLine(cx, cy + 2, cx, cy + 8, p);
        }

        private static void DrawDelete(SKCanvas canvas, SKRect r, WidgetFrame frame)
        {
            using var p = new SKPaint
            {
                IsAntialias = true, StrokeWidth = 1.4f, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round,
                Color = frame.Theme.TextColor.WithAlpha((byte)(frame.Alpha * 0.45f)),
            };
            float cx = r.MidX, cy = r.MidY, d = 4f;
            canvas.DrawLine(cx - d, cy - d, cx + d, cy + d, p);
            canvas.DrawLine(cx + d, cy - d, cx - d, cy + d, p);
        }

        private static void Button(SKCanvas canvas, SKRect r, string label, WidgetFrame frame, bool enabled)
        {
            byte a = (byte)(frame.Alpha * (enabled ? 1f : 0.35f));
            using var bg = new SKPaint { IsAntialias = true, Color = frame.Theme.TextColor.WithAlpha((byte)(a * 0.12f)) };
            using var fg = Ui.TextPaint(11.5f, frame.Theme.TextColor.WithAlpha(a), TextWeight.SemiBold, SKTextAlign.Center);
            canvas.DrawRoundRect(r, 6f, 6f, bg);
            canvas.DrawText(label, r.MidX, r.MidY + 4f, fg);
        }

        private (float X, float Y) ToLayout(float x, float y, SKRect rect)
        {
            float scale = Scale(rect);
            return ((x - rect.Width * 0.5f) / scale + LayoutW * 0.5f, (y - rect.Height * 0.5f) / scale + LayoutH * 0.5f);
        }

        private int RowAt(float lx, float ly)
        {
            for (int i = 0; i < _shown.Length; i++) if (RowRect(i).Contains(lx, ly)) return i;
            return -1;
        }

        public WidgetHit HitTest(float x, float y, SKRect rect)
        {
            if (Scale(rect) <= 0f) return WidgetHit.None;
            var (lx, ly) = ToLayout(x, y, rect);
            if (ClearBtn.Contains(lx, ly)) return new WidgetHit("clear");
            int row = RowAt(lx, ly);
            if (row < 0) return WidgetHit.None;
            string id = _shown[row].Id;
            var r = RowRect(row);
            if (PinRect(r).Contains(lx, ly)) return new WidgetHit("pin:" + id);
            if (DelRect(r).Contains(lx, ly)) return new WidgetHit("del:" + id);
            return new WidgetHit("copy:" + id);
        }

        public void OnAction(string? action, float x, float y)
        {
            if (action == null) return;
            if (action == "clear") { m._store.ClearUnpinned(); _scroll = 0; }
            else if (action.StartsWith("pin:", StringComparison.Ordinal)) m._store.TogglePin(action[4..]);
            else if (action.StartsWith("del:", StringComparison.Ordinal)) m._store.Remove(action[4..]);
            else if (action.StartsWith("copy:", StringComparison.Ordinal))
            {
                var item = m._store.Snapshot().FirstOrDefault(i => i.Id == action[5..]);
                if (item != null) m.CopyBack(item);
            }
            m._ctx.Host.RequestRedraw();
        }

        public void OnWheel(int delta, float x, float y)
        {
            _scroll += delta > 0 ? -1 : 1;
            m._ctx.Host.RequestRedraw();
        }
    }
}
