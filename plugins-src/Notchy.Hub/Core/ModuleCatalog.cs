using Notchy.Hub.Modules.Ai;
using Notchy.Hub.Modules.Clipboard;
using Notchy.Hub.Modules.Focus;
using Notchy.Hub.Modules.Google;
using Notchy.Hub.Modules.HomeAssistant;
using Notchy.Hub.Modules.Screenshot;
using Notchy.Hub.Modules.Status;
using Notchy.Hub.Modules.Todoist;

namespace Notchy.Hub.Core;

/// <summary>
/// Every module the Hub knows. A module appears in the Hub settings page as a toggle (off by
/// default) and in the island only while that toggle is on. New integrations are added here.
/// </summary>
internal static class ModuleCatalog
{
    internal sealed record Entry(string Key, string DisplayName, string SettingLabel, Func<NotchyContext, INotchyModule> Factory);

    public static readonly IReadOnlyList<Entry> All =
    [
        new(HaModule.ModuleKey, "Home Assistant", "Home Assistant", ctx => new HaModule(ctx)),
        new(FocusModule.ModuleKey, "Foco", "Timer de foco", ctx => new FocusModule(ctx)),
        new(ClipboardModule.ModuleKey, "Área de transferência", "Histórico da área de transferência", ctx => new ClipboardModule(ctx)),
        new(ScreenshotModule.ModuleKey, "Captura de tela", "Capturas de tela", ctx => new ScreenshotModule(ctx)),
        new(TodoistModule.ModuleKey, "Todoist", "Todoist", ctx => new TodoistModule(ctx)),
        new(GmailModule.ModuleKey, "Gmail", "Gmail", ctx => new GmailModule(ctx)),
        new(CalendarModule.ModuleKey, "Agenda", "Google Agenda", ctx => new CalendarModule(ctx)),
        new(AiModule.ModuleKey, "Perguntar à IA", "Perguntar à IA (Claude, Ollama, Muse)", ctx => new AiModule(ctx)),
        new("status", "Notchy Hub", "Status do Hub (diagnóstico)", ctx => new StatusModule(ctx)),
    ];
}
