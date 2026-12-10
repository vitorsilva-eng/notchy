using NotchPeninsula.Plugins;

namespace Notchy.Hub.Core;

/// <summary>
/// One integration (Home Assistant, Todoist, ...). Modules are created only when enabled in the
/// Hub settings, and their widget only when the host first lays it out.
/// </summary>
internal interface INotchyModule : IAsyncDisposable
{
    /// <summary>Short stable key, used for settings ("module.&lt;key&gt;") and the vault ("Notchy/&lt;key&gt;/...").</summary>
    string Key { get; }

    /// <summary>How often the shared scheduler calls <see cref="RefreshAsync"/>. Zero = never (push or on demand only).</summary>
    TimeSpan PollInterval { get; }

    /// <summary>True when the credentials the module needs are present.</summary>
    bool IsConfigured { get; }

    /// <summary>Builds the collapsed-island widget. Called once, the first time the host lays it out.</summary>
    IAutoWidthWidget CreateWidget();

    /// <summary>Fetches fresh data. Runs on a background thread; never overlaps itself.</summary>
    Task RefreshAsync(CancellationToken ct);
}
