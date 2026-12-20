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

## Phase 3: Home Assistant module

`Modules/HomeAssistant/` (Hub setting "Home Assistant", off by default). PLAN.md §3.1.

| Piece | File | What it does |
|---|---|---|
| Client | `HaClient.cs` | WebSocket `/api/websocket`: `auth`, then `subscribe_entities` for the pinned ids only; `call_service` for clicks. Reconnects after 2 s, 4 s, 8 s … up to 5 min (±20 % jitter), back to 2 s after any session that authenticated. A rejected token stops retrying until the settings change. Built on `ClientWebSocket` and `System.Text.Json` (no new package) |
| Domains | `HaEntity.cs` | Lights, switches, fans, covers, `input_boolean` (toggle); scenes, scripts (turn_on); buttons (press). Locks, alarm panels and climate are refused, also inside the client |
| Module | `HaModule.cs` | Pill "Casa · N" (N = pinned lights/switches on) with a link-state dot; detail page with up to 8 tiles, "Entidades" and "Conexão". Push only: no scheduler job, no polling |
| Connection window | `HaSetupWindow.cs` | URL + long-lived token; saves only after `GET /api/` answers 200. URL in the host settings (`ha.url`), token in Credential Manager (`Notchy/ha/token`) |
| Picker | `HaPickerWindow.cs` | One `GET /api/states` when opened, type to filter, click to pin (saved at once in `ha.pinned`) |
| Shared | `Core/Ui.cs`, `Core/ClipboardText.cs` | Field/button drawing and clipboard text for the Hub's windows |

Tested against a local fake HA (auth, `subscribe_entities`, `call_service`, a restart that refuses
connections for 5 s, 300 sensors changing 20×/s): subscribed to the 4 supported pinned ids (a pinned
lock was dropped), external changes arrived by push, service round trip 7–15 ms, reconnect after
the restart in ≈ 6 s (2 s + 4 s backoff), one attempt and then silence on a bad token, and no
messages at all from the busy unsubscribed sensors. Not yet tested against the real HA instance
(`homeassistant.local` did not resolve from this PC during the work). The timer → HA scene hook
waits for the focus timer (phase 2).

## Phase 2: local modules (plugin 0.2.0)

Three more Hub modules, each off by default (PLAN.md §3.8–3.10).

| Module | Files | What it does |
|---|---|---|
| Focus timer | `Modules/Focus/` | 25/5, 50/10 or custom (±5 min); pause, skip, stop. A 1 s timer exists only while a phase runs. Focus end → reminder, break starts; break end → reminder (click starts another block). The running phase survives a restart. Sessions in `hub\focus.csv`, "today" total on the page. "Casa no foco": at start switch an HA light/switch on (or run a scene/script), at the end switch it off, through `HaRest` (REST, works with or without the HA module on) |
| Clipboard history | `Modules/Clipboard/` | `AddClipboardFormatListener` on a message-only window on its own thread. Skips items marked to stay out of history (`ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory = 0`, `Clipboard Viewer Ignore`) and Notchy's own copies. Text and images encrypted with DPAPI (`Core/Dpapi.cs`) in `hub\clips`; 50 texts / 20 images unpinned, 24 h expiry; pin, ×, "Limpar". Thumbnails decoded off the render thread, dropped after 30 s unused |
| Screenshots | `Modules/Screenshot/` | "Recortar" opens `ms-screenclip:`; "Tela inteira" captures the monitor under the mouse (GDI), saves to the Windows Screenshots folder and copies. A `FileSystemWatcher` keeps the newest capture: Copiar / Abrir / Pasta / drag out |

Not done here: the media "tuning" item. The spectrum's WASAPI capture has no off switch in the host;
adding one changes host audio code, the same area as the intermittent startup hang, so the two go
together.

Tests: focus transitions, reminder, CSV and redraw rate with a fake host; clipboard store
(dedupe, caps, pin, clear, reload, nothing readable on disk); live clipboard: copies recorded,
both "keep out of history" markers honoured, 20 rapid copies by another app with no failure;
capture in 79 ms; preview decoded at 360 px. With HA, focus, clipboard, screenshot and status on:
0.38 % CPU over 60 s, 37–40 MB private, no child process.

## Startup hang fix and spectrum switch (2026-12-18)

- **Startup hang fixed.** `AudioAnalyzer` opened the WASAPI loopback capture in its constructor,
  on the UI thread, before the island window existed. `AudioClient.Initialize` sometimes blocks for
  a long time when the output endpoint is busy (app.log of 2026-12-10: one start waited 8 minutes,
  then failed with `E_INVALIDARG`; others waited 6–20 s). During the wait the process was alive,
  used ~0 % CPU and had no window. All Core Audio work of the analyser (device and volume
  subscriptions, capture start, restarts, release) now runs on its own MTA thread
  (`NPS-AudioCapture`); the constructor and `SetEnabled` never block. Check: 20 starts in a row with
  the spectrum off and 20 with it on all created the window (median 1.3 s / 1.1 s, max 3.5 s).
- **Spectrum on/off switch, off by default** ("Mostrar espectro", first row of the
  "Espectro animado" card; registry `NotchySpectrumEnabled`). Off: the capture thread is never
  started (switching off drops the capture and its Core Audio subscriptions), and the spectrum bars
  are not drawn. "Ritmo de fundo" still runs, without audio input. With nothing playing, idle CPU
  was about the same either way (off 0.40–0.42 %, on 0.41 %; the 0.38 % phase 2 figure is within
  this machine's noise); off saves 5 threads, ~2.3 MB private memory, and the capture cost while
  music plays.
- **Still open:** the volume controller (`SystemSettingsManager`) still reads the default endpoint
  on the UI thread at startup. It has always returned quickly (≤ 1.2 s; once it failed with
  "element not found"), so it was left alone to keep the diff small. Rare process-wide pauses of
  up to ~11 s were also seen during the test loops on a heavily loaded machine (UI thread and
  thread pool both silent); the window always appeared afterwards.

## Hide in borderless full screen (2026-12-20)

Upstream's "Ocultar em tela cheia" asks Windows (`SHQueryUserNotificationState`), which reports
exclusive full screen and presentations but not "borderless windowed" games such as League of
Legends, so the island stayed on top of them. `Core/FullscreenDetector.cs` adds a second test to the
same 0.8 s probe: the foreground window has no title bar and covers the island's monitor. Desktop,
taskbar, Task View and normal windows (maximized ones included) are ignored. Host diff: two lines in
`Core/NotchWindow.cs`. Still needs "Ocultar automaticamente" and "Ocultar em tela cheia" on.

Tests: borderless window covering the monitor → hidden; larger than the monitor → hidden; half the
screen → shown; maximized normal window → shown; captioned window covering the monitor → shown.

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
