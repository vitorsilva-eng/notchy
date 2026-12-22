using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Notchy.Hub.Core;

/// <summary>
/// Stands in for a module's widget. The module itself (its clients, caches, polling job) is only
/// built the first time the host lays the widget out or opens its detail page, so a module that is
/// enabled but never shown costs one small object.
/// </summary>
internal sealed class LazyWidget : IAutoWidthWidget, IDisposable
{
    private readonly NotchyContext _ctx;
    private readonly Func<NotchyContext, INotchyModule> _factory;
    private readonly object _gate = new();
    private INotchyModule? _module;
    private IAutoWidthWidget? _inner;
    private IDisposable? _job;
    private IPluginHost? _activatedWith;
    private bool _failed;
    private volatile bool _enabled;

    public LazyWidget(string key, string displayName, NotchyContext ctx, Func<NotchyContext, INotchyModule> factory)
    {
        Key = key;
        Id = "dev.notchy.hub." + key;
        DisplayName = displayName;
        _ctx = ctx;
        _factory = factory;
        DetailPage = new LazyDetailPage(this);
    }

    public string Key { get; }
    public string Id { get; }
    public string DisplayName { get; }
    public IDetailPage? DetailPage { get; }

    public bool IsCreated => _inner != null;

    public bool Enabled => _enabled;

    /// <summary>
    /// Turns the module on or off at run time (the host has no "unregister widget"). A disabled
    /// widget lays out as nothing, so the host hides it; its module is disposed.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        if (!enabled)
        {
            lock (_gate)
            {
                _inner?.OnDeactivate();
                _inner = null;
                _failed = false;
                Dispose();
            }
            HubLog.Info($"module {Key} stopped");
        }
    }

    /// <summary>The real widget, created on first call. Null if the module failed to start.</summary>
    private IAutoWidthWidget? Inner
    {
        get
        {
            if (!_enabled) return null;
            if (_inner != null || _failed) return _inner;
            lock (_gate)
            {
                if (!_enabled) return null;
                if (_inner != null || _failed) return _inner;
                try
                {
                    var module = _factory(_ctx);
                    var widget = module.CreateWidget();
                    if (module.PollInterval > TimeSpan.Zero)
                        _job = _ctx.Scheduler.Add(Key, module.PollInterval, module.RefreshAsync);
                    if (_activatedWith != null) widget.OnActivate(_activatedWith);
                    _module = module;
                    _inner = widget;
                    HubLog.Info($"module {Key} started");
                }
                catch (Exception ex)
                {
                    _failed = true;
                    HubLog.Error($"module {Key} failed to start", ex);
                }
                return _inner;
            }
        }
    }

    internal IDetailPage? InnerDetailPage => Inner?.DetailPage;

    public bool WidthVaries => Inner?.WidthVaries ?? false;

    public Box? Layout(float availableHeight) => Inner?.Layout(availableHeight);

    public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame) => Inner?.Draw(canvas, rect, frame);

    public WidgetHit HitTest(float x, float y, SKRect rect) => _inner?.HitTest(x, y, rect) ?? WidgetHit.None;

    public void OnLeftClick(string? action, float x, float y) => _inner?.OnLeftClick(action, x, y);

    public void OnRightClick() => _inner?.OnRightClick();

    public bool AcceptsFileDropWhenCollapsed => Inner?.AcceptsFileDropWhenCollapsed ?? false;

    public bool AcceptsRightClick => _inner?.AcceptsRightClick ?? false;

    public bool AcceptsDoubleClick => _inner?.AcceptsDoubleClick ?? false;

    public void OnLeftDoubleClick(float x, float y) => _inner?.OnLeftDoubleClick(x, y);

    public void OnRightDoubleClick(float x, float y) => _inner?.OnRightDoubleClick(x, y);

    public void OnActivate(IPluginHost host)
    {
        _activatedWith = host;
        _inner?.OnActivate(host);
    }

    public void OnDeactivate()
    {
        _activatedWith = null;
        _inner?.OnDeactivate();
    }

    public void Dispose()
    {
        _job?.Dispose();
        _job = null;
        var m = _module;
        _module = null;
        if (m != null)
        {
            try { m.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); }
            catch (Exception ex) { HubLog.Warn($"module {Key} dispose: {ex.Message}"); }
        }
    }

    /// <summary>Forwards to the module's detail page; draws nothing while the module has none.</summary>
    private sealed class LazyDetailPage(LazyWidget owner) : IDetailPage
    {
        private IDetailPage? P => owner.InnerDetailPage;

        public float MeasureWidth() => P?.MeasureWidth() ?? 0f;
        public float MeasureHeight() => P?.MeasureHeight() ?? 0f;
        public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame) => P?.Draw(canvas, rect, frame);
        public WidgetHit HitTest(float x, float y, SKRect rect) => P?.HitTest(x, y, rect) ?? WidgetHit.None;
        public void OnAction(string? action, float x, float y) => P?.OnAction(action, x, y);
        public void OnMouseDown(float x, float y) => P?.OnMouseDown(x, y);
        public void OnMouseMove(float x, float y) => P?.OnMouseMove(x, y);
        public void OnMouseUp(float x, float y) => P?.OnMouseUp(x, y);
        public void OnMouseLeave() => P?.OnMouseLeave();
        public bool WantsWheel => P?.WantsWheel ?? false;
        public void OnWheel(int delta, float x, float y) => P?.OnWheel(delta, x, y);
        public bool AcceptsRightClick => P?.AcceptsRightClick ?? false;
        public void OnRightClick(float x, float y) => P?.OnRightClick(x, y);
        public bool AcceptsDoubleClick => P?.AcceptsDoubleClick ?? false;
        public void OnLeftDoubleClick(float x, float y) => P?.OnLeftDoubleClick(x, y);
        public void OnRightDoubleClick(float x, float y) => P?.OnRightDoubleClick(x, y);
        public bool OnFilesDragEnter(int count) => P?.OnFilesDragEnter(count) ?? false;
        public void OnFilesDragOver(float x, float y) => P?.OnFilesDragOver(x, y);
        public void OnFilesDragLeave() => P?.OnFilesDragLeave();
        public void OnFilesDrop(string[] paths) => P?.OnFilesDrop(paths);
        public TimeSpan AutoCollapseDelay => P?.AutoCollapseDelay ?? TimeSpan.Zero;
        public bool ResizeWithContent => P?.ResizeWithContent ?? false;
    }
}
