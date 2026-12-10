# Notchy: changes from upstream NotchPeninsula

Host changes are kept small so upstream can still be merged (see PLAN.md §4.3).

## Phase 0 (2026-12-10)

- **Rebrand.** Visible name, tray text, single-instance mutex, registry key
  (`HKCU\SOFTWARE\Notchy`) and data folders (`%LOCALAPPDATA%\Notchy`, `%TEMP%\Notchy`) now come
  from `Core/AppIdentity.cs`. Notchy and NotchPeninsula can be installed side by side without
  sharing settings.
- **Kept on purpose:** the assembly name `NotchPeninsula` and the `NotchPeninsula.*` namespaces,
  so plugins built against the upstream host still load. CI renames the published exe to
  `Notchy.exe`.
- **Update checks disabled** (`UpdateManager.UpdateChecksEnabled = false`): upstream's checker
  would offer NotchPeninsula builds as updates. Re-enable once the fork publishes releases.
- **Sounds replaced.** Upstream's built-in sounds were copies of iPhone/watchOS, WeChat, QQ and
  Telegram sounds, which cannot be redistributed. Replaced with six synthesised sounds
  (Chime, Done, Glass, Pop, Rise, Soft).
- **CI.** `.github/workflows/notchy-build.yml` builds and publishes on every push/PR. The upstream
  star-history workflow only runs in the upstream repository.
- **Plugin market disabled** (`ConsoleWindow.MarketEnabled = false`). Upstream's market lists,
  downloads and loads plugin DLLs from `nps.georgewu.top` and posts ratings there. With the flag
  off, the market tab shows a message instead of fetching, and install, rating and the "open
  marketplace" link do nothing. Local plugins still install through Import (.dll / .zip) or by
  copying into `plugins\`.
- **Portuguese UI (pt-BR).** Translation happens at draw time: every `DrawText` / `MeasureText`
  call passes its text through `L.T()` (`Core/Localization.cs`), which looks it up in
  `data/i18n/pt-BR.json` (original Chinese text → Portuguese, with `{0}` templates for
  interpolated strings). The literals themselves are untouched, because many of them are also
  used as data (process names, Windows toast text matching, stored settings). 624 entries cover
  the settings window, onboarding, tray menu and island texts; log messages stay in Chinese.
  Set `HKCU\SOFTWARE\Notchy\Language = zh` to see the original UI.
- **No notification text in the log.** Upstream wrote the title and body of every Windows
  notification (and chat/window titles when activating an app) to `app.log`, which the
  "Diagnóstico" button packs for sharing. The log now keeps only the app name and the text length.
- **Plugin settings button restored** ("Ajustes" in each plugin row, only for plugins that
  register a settings page). Upstream had removed the entry point, leaving the pages unreachable.
- **Idle frame pacing.** The island renders at 10 fps while nothing on it changes (see Baseline).
- **Fewer outside network calls.** The dead-session rules are no longer downloaded from the upstream
  author's server (`DeadSessionRules.RemoteRulesEnabled = false`); the built-in rules file is used.
  The Chinese lyrics and cover services are off (`MediaController.ChineseLyricSourcesEnabled = false`),
  so track titles and artists are no longer sent to them. LRCLIB stays on for synced lyrics, and covers
  come from the media session itself.

## Phase 1: Notchy.Hub plugin skeleton

All new integrations live in one plugin, `plugins-src/Notchy.Hub` (built separately; the host
project excludes `plugins-src/**`). CI builds it into `publish/plugins/Notchy.Hub.dll`.

| Piece | File | What it does |
|---|---|---|
| Entry point | `NotchyHubPlugin.cs` | Registers one lazy widget per module and the "Notchy Hub" settings page (one toggle per module, all off by default) |
| Context | `Core/NotchyContext.cs` | Shared services; the single `HttpClient` (pooled, counted) is created only on first use |
| Token vault | `Core/TokenVault.cs` | Secrets in Windows Credential Manager as `Notchy/<module>/<name>` (DPAPI, per user) |
| Credential window | `Core/CredentialWindow.cs` | Masked input with Ctrl+V paste; writes straight to the vault |
| Scheduler | `Core/Scheduler.cs` | One 5 s host timer for all polling; coalesces nearly-due jobs, ×5 intervals while the session is locked, exponential backoff on failure |
| Cache | `Core/JsonCache.cs` | Last-known data per module in `%LOCALAPPDATA%\Notchy\hub\cache` |
| Lazy widget | `Core/LazyWidget.cs` | Builds a module only when it is enabled and first laid out; turning it off disposes it |
| Diagnostic module | `Modules/Status/` | Optional "Hub" pill with scheduler/HTTP/vault status and a vault test |

Measured (8 cores, media paused): Hub loaded with no module on 33.9 MB private; with the status
module on 34.7–36.1 MB private and 0.39–0.48 % CPU, 0 TCP connections. Plugin load time 63 ms.

## Network calls made by the upstream code

| Endpoint | Purpose | In Notchy |
|---|---|---|
| `api.georgewu.top/nps-dsous/v1/rules` | Remote rules for detecting dead media sessions | Off (built-in rules) |
| `nps.georgewu.top` (`/market`, `/plugins.php`, `/admin/api.php`) | Plugin market | Off |
| `music.163.com`, `c.y.qq.com`, `y.gtimg.cn`, `api.vkeys.cn` | Lyrics and album art lookups | Off |
| `lrclib.net` | Synced lyrics, only when "show lyrics" is on | On |
| `api.github.com/repos/GEORGEWWWU/...`, `gh-proxy.org` mirrors | Update check | Off |

With lyrics off (the default), Notchy opened no TCP connection in a 4-minute test.

## Baseline (phase 0)

See `bench.csv`. Both runs had media playing, so the media/spectrum path was active; a second
baseline with no media and with the spectrum turned off is still to be taken before the
budget in PLAN.md §5.1 is confirmed.

- **Private memory ≈ 33–36 MB**: well inside the 80 MB target, leaving ~45 MB for the plugins.
- **Working set ≈ 180–225 MB**: mostly shared/GPU-mapped pages (SkiaSharp, D3D). Private memory is
  the number the budget uses.
- **CPU 0.7–1.5 % of all cores with media playing, ≈ 1.1 % with media paused** (before idle pacing).
  Cause: the render thread ran at the monitor's refresh rate even when nothing on the island changed.
- **Idle frame pacing** (`NotchWindow.RenderThreadLoop`): after 10 frames in a row with nothing sent
  to the screen and no animation or toast, the loop drops to 10 fps. Mouse input, hotkeys and new
  toasts wake it at once, and any frame that changes pixels brings it back to the full rate.
  With media paused: **0.23–0.40 %** (was ≈ 1.1 %).
