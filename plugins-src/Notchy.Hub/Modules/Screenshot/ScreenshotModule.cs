using System.Diagnostics;
using NotchPeninsula.Plugins;
using Notchy.Hub.Core;
using Notchy.Hub.Modules.Clipboard;
using SkiaSharp;

namespace Notchy.Hub.Modules.Screenshot;

/// <summary>
/// Screenshots. "Recortar" opens Windows' own snipping overlay (ms-screenclip:), "Tela inteira"
/// captures the monitor under the mouse at once (saved to the Screenshots folder and copied).
/// A FileSystemWatcher on the Screenshots folder (idle cost: one pending OS call) keeps the newest
/// capture, whoever made it; the page shows it with Copiar / Abrir / Pasta, and it can be dragged
/// out. The preview is decoded small, in the background, and dropped after 30 s unused.
/// </summary>
internal sealed class ScreenshotModule : INotchyModule
{
    internal const string ModuleKey = "screenshot";
    internal const string WidgetId = "dev.notchy.hub." + ModuleKey;
    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(2);
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg"];

    private readonly NotchyContext _ctx;
    private readonly string _folder;
    private readonly FileSystemWatcher? _watcher;
    private readonly object _gate = new();
    private readonly Timer _settle, _freshEnd, _previewIdle;
    private string? _latest;
    private DateTime _latestSeenUtc;
    private SKImage? _preview;
    private string? _previewFor;
    private bool _previewLoading;
    private DateTime _previewUsedUtc;
    private volatile bool _disposed;

    public ScreenshotModule(NotchyContext ctx)
    {
        _ctx = ctx;
        _folder = ScreenCapture.ScreenshotsFolder();
        _settle = new Timer(_ => Settled(), null, Timeout.Infinite, Timeout.Infinite);
        _freshEnd = new Timer(_ => { if (!_disposed) _ctx.Host.RequestRedraw(); }, null, Timeout.Infinite, Timeout.Infinite);
        _previewIdle = new Timer(_ => DropIdlePreview(), null, Timeout.Infinite, Timeout.Infinite);
        _latest = NewestFile();
        try
        {
            Directory.CreateDirectory(_folder);
            _watcher = new FileSystemWatcher(_folder) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName };
            _watcher.Created += (_, e) => OnFile(e.FullPath);
            _watcher.Renamed += (_, e) => OnFile(e.FullPath);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { HubLog.Warn($"[shot] cannot watch the Screenshots folder: {ex.GetType().Name}"); }
    }

    public string Key => ModuleKey;
    public TimeSpan PollInterval => TimeSpan.Zero;
    public bool IsConfigured => true;
    public IAutoWidthWidget CreateWidget() => new Widget(this);
    public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;

    private bool IsFresh => _latest != null && DateTime.UtcNow - _latestSeenUtc < FreshFor;

    private static bool IsImage(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private string? NewestFile()
    {
        try
        {
            if (!Directory.Exists(_folder)) return null;
            return new DirectoryInfo(_folder).EnumerateFiles()
                .Where(f => IsImage(f.Name)).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
        }
        catch { return null; }
    }

    private string? _pending;

    private void OnFile(string path)
    {
        if (!IsImage(path)) return;
        lock (_gate) _pending = path;
        _settle.Change(600, Timeout.Infinite);   // let the writer finish the file
    }

    private void Settled()
    {
        string? path;
        lock (_gate) { path = _pending; _pending = null; }
        if (path == null || _disposed || !File.Exists(path)) return;
        lock (_gate)
        {
            _latest = path;
            _latestSeenUtc = DateTime.UtcNow;
        }
        _freshEnd.Change(FreshFor + TimeSpan.FromMilliseconds(200), Timeout.InfiniteTimeSpan);
        HubLog.Info("[shot] new capture in the Screenshots folder");
        _ctx.Host.RequestRedraw();
    }

    // ---- actions ----

    private void Snip()
    {
        _ctx.Host.CloseDetailPage();
        try { Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true }); }
        catch (Exception ex) { HubLog.Warn($"[shot] snipping overlay failed: {ex.GetType().Name}"); }
    }

    private void CaptureNow()
    {
        _ctx.Host.CloseDetailPage();
        _ = Task.Run(async () =>
        {
            await Task.Delay(450);   // let the island fold away first
            try
            {
                using var bmp = ScreenCapture.CaptureMonitorUnderCursor();
                if (bmp == null) { HubLog.Warn("[shot] capture failed"); return; }
                string path = ScreenCapture.Save(bmp);
                ClipboardWriter.SetImage(bmp);
                _ctx.Host.PostReminder(new ReminderData
                {
                    Title = "Captura salva e copiada", Body = Path.GetFileName(path), Source = "Captura",
                    IconPath = path, Duration = TimeSpan.FromSeconds(4),
                    OnClick = () => _ctx.Host.OpenDetailPage(WidgetId),
                });
                HubLog.Info($"[shot] captured {bmp.Width}x{bmp.Height}");
            }
            catch (Exception ex) { HubLog.Warn($"[shot] capture failed: {ex.GetType().Name}"); }
        });
    }

    private void CopyLatest()
    {
        string? path = _latest;
        if (path == null) return;
        _ = Task.Run(() =>
        {
            try
            {
                using var bmp = SKBitmap.Decode(path);
                if (bmp != null && ClipboardWriter.SetImage(bmp)) _ctx.Host.CloseDetailPage();
            }
            catch (Exception ex) { HubLog.Warn($"[shot] copy failed: {ex.GetType().Name}"); }
        });
    }

    private void OpenLatest()
    {
        if (_latest == null || !File.Exists(_latest)) return;
        Shell(_latest);
    }

    private void OpenFolder()
    {
        if (_latest != null && File.Exists(_latest))
            Shell("explorer.exe", $"/select,\"{_latest}\"");
        else
            Shell(_folder);
    }

    private static void Shell(string file, string? args = null)
    {
        try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true, Arguments = args ?? "" }); }
        catch (Exception ex) { HubLog.Warn($"[shot] open failed: {ex.GetType().Name}"); }
    }

    private void DragOut()
    {
        if (_latest != null) _ctx.Host.StartFileDrag([_latest]);
    }

    // ---- preview ----

    private SKImage? Preview()
    {
        string? path = _latest;
        if (path == null) return null;
        lock (_gate)
        {
            _previewUsedUtc = DateTime.UtcNow;
            if (_previewFor == path) return _preview;
            if (_previewLoading) return _preview;
            _previewLoading = true;
        }
        _ = Task.Run(() =>
        {
            SKImage? img = null;
            try { img = DecodeSmall(path, 360); }
            catch { }
            lock (_gate)
            {
                _preview?.Dispose();
                _preview = img;
                _previewFor = path;
                _previewLoading = false;
            }
            _previewIdle.Change(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
            if (!_disposed) _ctx.Host.RequestRedraw();
        });
        return null;
    }

    /// <summary>Decodes at a reduced size when the codec can (JPEG), then scales to <paramref name="maxW"/>.</summary>
    private static SKImage? DecodeSmall(string path, int maxW)
    {
        using var codec = SKCodec.Create(path);
        if (codec == null) return null;
        float scale = Math.Min(1f, (float)maxW / codec.Info.Width);
        var dims = codec.GetScaledDimensions(scale);
        var info = new SKImageInfo(dims.Width, dims.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        var r = codec.GetPixels(info, bmp.GetPixels());
        SKBitmap? final = bmp;
        if (r != SKCodecResult.Success && r != SKCodecResult.IncompleteInput)
        {
            final = SKBitmap.Decode(codec);   // codec cannot scale this format: full decode
            if (final == null) return null;
        }
        if (final.Width > maxW)
        {
            var small = final.Resize(new SKImageInfo(maxW, Math.Max(1, final.Height * maxW / final.Width)), SKFilterQuality.Medium);
            if (!ReferenceEquals(final, bmp)) final.Dispose();
            final = small;
        }
        var image = SKImage.FromBitmap(final);
        if (!ReferenceEquals(final, bmp)) final?.Dispose();
        return image;
    }

    private void DropIdlePreview()
    {
        lock (_gate)
        {
            if (_preview == null || DateTime.UtcNow - _previewUsedUtc < TimeSpan.FromSeconds(30)) return;
            _preview.Dispose();
            _preview = null;
            _previewFor = null;
            _previewIdle.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _watcher?.Dispose();
        _settle.Dispose();
        _freshEnd.Dispose();
        _previewIdle.Dispose();
        lock (_gate) { _preview?.Dispose(); _preview = null; }
        return ValueTask.CompletedTask;
    }

    // ---- collapsed pill ----

    private sealed class Widget(ScreenshotModule m) : IAutoWidthWidget
    {
        private IPluginHost? _host;

        public string Id => WidgetId;
        public string DisplayName => "Captura de tela";
        public IDetailPage? DetailPage { get; } = new Detail(m);

        public Box? Layout(float availableHeight) => WidgetKit.Row(WidgetKit.Icon(15f));

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            var c = WidgetKit.ContentRect(rect);
            float cy = c.MidY + frame.TextOffsetY, x = c.Left;
            using var p = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, StrokeJoin = SKStrokeJoin.Round,
                Color = frame.Theme.TextColor.WithAlpha(frame.Alpha),
            };
            canvas.DrawRoundRect(new SKRect(x + 0.5f, cy - 4.5f, x + 13.5f, cy + 5.5f), 2.5f, 2.5f, p);
            canvas.DrawLine(x + 4.5f, cy - 4.5f, x + 5.5f, cy - 6.5f, p);
            canvas.DrawLine(x + 5.5f, cy - 6.5f, x + 8.5f, cy - 6.5f, p);
            canvas.DrawLine(x + 8.5f, cy - 6.5f, x + 9.5f, cy - 4.5f, p);
            canvas.DrawCircle(x + 7f, cy + 0.5f, 2.6f, p);
            if (m.IsFresh)
            {
                using var dot = new SKPaint { IsAntialias = true, Color = Ui.Accent.WithAlpha(frame.Alpha) };
                canvas.DrawCircle(x + 13.5f, cy - 5f, 2.6f, dot);
            }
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

    private sealed class Detail(ScreenshotModule m) : IDetailPage
    {
        private const float LayoutW = 360f, LayoutH = 214f, PadX = 14f;
        private static readonly SKRect SnipBtn = new(PadX, 40, PadX + 104, 66);
        private static readonly SKRect FullBtn = new(SnipBtn.Right + 8, 40, SnipBtn.Right + 112, 66);
        private static readonly SKRect PreviewRect = new(PadX, 80, PadX + 200, 80 + 112);
        private static readonly SKRect CopyBtn = new(PreviewRect.Right + 12, 80, LayoutW - PadX, 104);
        private static readonly SKRect OpenBtn = new(CopyBtn.Left, 110, LayoutW - PadX, 134);
        private static readonly SKRect FolderBtn = new(CopyBtn.Left, 140, LayoutW - PadX, 164);
        private SKRect _rect;
        private (float X, float Y)? _down;

        public float MeasureWidth() => LayoutW;
        public float MeasureHeight() => LayoutH;

        private static float Scale(SKRect rect) => Math.Min(Math.Min(rect.Width / LayoutW, rect.Height / LayoutH), 1f);

        private (float X, float Y) ToLayout(float x, float y, SKRect rect)
        {
            float s = Scale(rect);
            return ((x - rect.Width * 0.5f) / s + LayoutW * 0.5f, (y - rect.Height * 0.5f) / s + LayoutH * 0.5f);
        }

        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
        {
            _rect = rect;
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
            using var title = Ui.TextPaint(13.5f, text.WithAlpha(a), TextWeight.SemiBold);
            using var small = Ui.TextPaint(11f, frame.Theme.SubTextColor.WithAlpha(a));
            canvas.DrawText("Capturas", PadX, 27f, title);
            Button(canvas, SnipBtn, "Recortar", frame, true);
            Button(canvas, FullBtn, "Tela inteira", frame, true);

            using var box = new SKPaint { IsAntialias = true, Color = text.WithAlpha((byte)(a * 0.07f)) };
            canvas.DrawRoundRect(PreviewRect, 8f, 8f, box);
            string? latest = m._latest;
            if (latest == null)
            {
                canvas.DrawText("Nenhuma captura ainda", PreviewRect.Left + 12, PreviewRect.MidY + 4, small);
            }
            else
            {
                var img = m.Preview();
                if (img != null)
                {
                    float s = Math.Min(PreviewRect.Width / img.Width, PreviewRect.Height / img.Height);
                    var dst = SKRect.Create(PreviewRect.MidX - img.Width * s / 2, PreviewRect.MidY - img.Height * s / 2, img.Width * s, img.Height * s);
                    using var ip = new SKPaint { FilterQuality = SKFilterQuality.Medium, Color = SKColors.White.WithAlpha(a) };
                    canvas.Save();
                    canvas.ClipRoundRect(new SKRoundRect(PreviewRect, 8f), antialias: true);
                    canvas.DrawImage(img, dst, ip);
                    canvas.Restore();
                }
                canvas.DrawText(Ui.Ellipsize(Path.GetFileName(latest), small, PreviewRect.Width), PreviewRect.Left, PreviewRect.Bottom + 15, small);
            }
            bool has = latest != null;
            Button(canvas, CopyBtn, "Copiar", frame, has);
            Button(canvas, OpenBtn, "Abrir", frame, has);
            Button(canvas, FolderBtn, "Pasta", frame, true);
            if (has) canvas.DrawText("Arraste a prévia", CopyBtn.Left, FolderBtn.Bottom + 18, small);
        }

        private static void Button(SKCanvas canvas, SKRect r, string label, WidgetFrame frame, bool enabled)
        {
            byte a = (byte)(frame.Alpha * (enabled ? 1f : 0.35f));
            using var bg = new SKPaint { IsAntialias = true, Color = frame.Theme.TextColor.WithAlpha((byte)(a * 0.12f)) };
            using var fg = Ui.TextPaint(12f, frame.Theme.TextColor.WithAlpha(a), TextWeight.SemiBold, SKTextAlign.Center);
            canvas.DrawRoundRect(r, 7f, 7f, bg);
            canvas.DrawText(label, r.MidX, r.MidY + 4.2f, fg);
        }

        public WidgetHit HitTest(float x, float y, SKRect rect)
        {
            if (Scale(rect) <= 0f) return WidgetHit.None;
            var (lx, ly) = ToLayout(x, y, rect);
            bool has = m._latest != null;
            if (SnipBtn.Contains(lx, ly)) return new WidgetHit("snip");
            if (FullBtn.Contains(lx, ly)) return new WidgetHit("full");
            if (has && CopyBtn.Contains(lx, ly)) return new WidgetHit("copy");
            if (has && OpenBtn.Contains(lx, ly)) return new WidgetHit("open");
            if (FolderBtn.Contains(lx, ly)) return new WidgetHit("folder");
            return WidgetHit.None;   // the preview uses the mouse events (drag out)
        }

        public void OnAction(string? action, float x, float y)
        {
            switch (action)
            {
                case "snip": m.Snip(); break;
                case "full": m.CaptureNow(); break;
                case "copy": m.CopyLatest(); break;
                case "open": m.OpenLatest(); break;
                case "folder": m.OpenFolder(); break;
            }
        }

        public void OnMouseDown(float x, float y)
        {
            var (lx, ly) = ToLayout(x, y, _rect);
            _down = m._latest != null && PreviewRect.Contains(lx, ly) ? (x, y) : null;
        }

        public void OnMouseMove(float x, float y)
        {
            if (_down is not { } d) return;
            if (Math.Abs(x - d.X) + Math.Abs(y - d.Y) < 6f) return;
            _down = null;
            m.DragOut();
        }

        public void OnMouseUp(float x, float y) => _down = null;
        public void OnMouseLeave() => _down = null;
    }
}
