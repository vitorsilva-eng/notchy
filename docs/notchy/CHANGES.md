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

## Phase 4: productivity modules (plugin 0.3.0, 2026-12-21)

Three more Hub modules, each off by default, plus one Google sign-in shared by two of them.

| Module | Files | What it does |
|---|---|---|
| Todoist | `Modules/Todoist/` | Today + overdue tasks (overdue first, then time, then priority). Incremental `api/v1/sync` every 2 min with a sync token; state DPAPI-encrypted in `hub\todoist\state.bin`. Circle completes (`item_close`, optimistic), text opens the task; "Adicionar" uses quick add (natural dates, `#project`, `p1`). Token in the vault (`Notchy/todoist/token`) |
| Google sign-in | `Modules/Google/GoogleAuth.cs`, `GoogleSetupWindow.cs`, `GoogleUi.cs` | OAuth for an installed app: PKCE S256 + `state`, loopback redirect on 127.0.0.1 with a random port, 5 min timeout, read-only scopes (`gmail.readonly`, `calendar.readonly`). The user's own Cloud client (paste the downloaded JSON); client ID, secret and refresh token in the vault. Expired or revoked grant → back to "Entrar"; "Sair" revokes |
| Gmail | `Modules/Google/GmailModule.cs` | Unread conversations in the inbox (`labels/INBOX?fields=threadsUnread`) and the 5 newest unread (`messages.list` + metadata only for new ids) every 3 min. Nothing written to disk. Click opens the thread in the browser |
| Google Agenda | `Modules/Google/CalendarModule.cs` | Next 24 h of the primary calendar every 5 min; declined and cancelled events skipped. Pill: next meeting ("em 12 min", "Agora"). Reminder 5 min before, click joins (Meet, or a Teams/Zoom/Meet link found in the location or description) |

Deviations from PLAN.md: Calendar re-reads a 24 h window instead of `nextSyncToken` (Google does not
allow a sync token together with `timeMin`/`timeMax`); Gmail reads the label count and a short list
instead of `history.list`. Both are one or two small requests per poll. A 403 from Google (API off
in the Cloud project) is shown as such on the page instead of "Sem conexão". Not built: the
"focus on this task" link from Todoist to the focus timer.

Tests: Todoist sync with fake data (full, incremental complete/move/delete, encrypted state reload);
calendar parsing (declined, cancelled, all-day, Meet and Teams links); sender parsing; client JSON
parsing; loopback redirect (success, wrong state, access denied, other paths 404). Live: the user
signed in to Google and Todoist and confirmed Todoist and Agenda work. Gmail answered 403 because
the Gmail API was not yet enabled in the user's Cloud project (pending on the user's side).
Measured on the user's running instance (~2 min uptime, user working): 0.56–0.65 % CPU over three
20 s windows, 46.1 MB private, 29 threads.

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

## Phase 5: AI (plugin 0.4.0)

New module "Perguntar à IA" (`Modules/Ai`), off until switched on like the others.

- **Providers** behind `IAiProvider`, all streaming, no SDK: Claude through the user's own `claude`
  command (counts against their plan), Claude API (`claude-haiku-5-5`, `claude-sonnet-5-6`), Ollama on
  this PC and Muse (Meta), the last two through one OpenAI-compatible class whose model list comes
  from the service. API keys live only in Credential Manager.
- **The `claude` command** is started per answer with no tools, no MCP servers, safe mode and no saved
  session; the question goes through stdin. `ANTHROPIC_API_KEY`/`ANTHROPIC_AUTH_TOKEN` are removed from
  its environment so it never bills an API key by accident.
- **Asking:** Ctrl+Alt+P or "Perguntar". Files can be dropped on the collapsed island or the page
  (text, images, PDF; PDF only with Claude). Images are shrunk to 1568 px first. "Colar" attaches the
  clipboard, "Captura" the newest screenshot, and each e-mail on the Gmail page gets "Resumir", which
  reads that one message's text on the click.
- **After the answer:** copy, or create a Todoist task (question as title, answer as description).
- **History:** last 20 exchanges, text only, in `hub\ai\history.bin`, encrypted with DPAPI. "Nova"
  deletes it.
- **Cost at idle:** no timer or polling; one thread blocked waiting for the hotkey while the module is on.
- **Host contract:** `LazyWidget` now forwards `AcceptsFileDropWhenCollapsed`.
- **Checked:** both HTTP formats against a local fake server (split UTF-8, 400/401, refusal, cut
  stream, cancel), Ollama for real (text, image, follow-up; first text ~65 ms warm with `qwen2.5:3b`,
  ~1.2 s with `gemma3:4b`, 9-29 s when the model still has to load).
- **Not checked yet:** a real answer from Claude (the PC's `claude` login had expired and there is no
  API key) or from Muse (no key; availability in Brazil unknown), and the hotkey and drop on the
  running island. So the "< 1 s to first token" goal is only confirmed for a warm local model.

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
