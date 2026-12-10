using NotchPeninsula.Plugins;
using Notchy.Hub.Core;

namespace Notchy.Hub;

/// <summary>
/// Entry point. Builds the shared context, registers one lazy widget per catalog module and the
/// Hub settings page. Nothing else runs until the user turns a module on.
/// </summary>
public sealed class NotchyHubPlugin : INotchPlugin, IDisposable
{
    public string Id => "dev.notchy.hub";
    public string DisplayName => "Notchy Hub";
    public string Version => typeof(NotchyHubPlugin).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    public string Author => "Notchy";

    private NotchyContext? _ctx;
    private readonly List<LazyWidget> _widgets = new();
    private IPluginHost? _host;

    public void Initialize(IPluginHost host)
    {
        _host = host;
        _ctx = new NotchyContext(host);

        foreach (var m in ModuleCatalog.All)
        {
            var w = new LazyWidget(m.Key, m.DisplayName, _ctx, m.Factory);
            w.SetEnabled(_ctx.IsModuleEnabled(m.Key));
            _widgets.Add(w);
            host.RegisterWidget(w);
        }

        host.RegisterSettingsPage(new HubSettingsPage());
        host.SettingsChanged += OnSettingsChanged;
        host.RegisterUninstallDirectory(_ctx.DataDir);

        HubLog.Info($"loaded {Version}: {_widgets.Count(w => w.Enabled)} of {_widgets.Count} modules on");
    }

    private void OnSettingsChanged()
    {
        if (_ctx == null || _host == null) return;
        bool changed = false;
        foreach (var w in _widgets)
        {
            bool on = _ctx.IsModuleEnabled(w.Key);
            if (on == w.Enabled) continue;
            w.SetEnabled(on);
            changed = true;
        }
        if (changed) _host.InvalidateWidgetLayout();
    }

    public void Dispose()
    {
        if (_host != null) _host.SettingsChanged -= OnSettingsChanged;
        foreach (var w in _widgets) w.Dispose();
        _widgets.Clear();
        _ctx?.Dispose();
        _ctx = null;
        HubLog.Info("unloaded");
    }

    private sealed class HubSettingsPage : ISettingsPage
    {
        public string Title => "Notchy Hub";

        public IReadOnlyList<SettingControl> Controls { get; } =
            ModuleCatalog.All.Select(m => (SettingControl)new ToggleSetting("module." + m.Key, m.SettingLabel, false)).ToList();
    }
}
