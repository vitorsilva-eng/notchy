# Notchy for Windows: Development Plan

*Prepared 2026-12-10. Status: proposal. Two inputs were left blank in the brief; this plan fills them with defaults, marked **[ASSUMED]**, which you can override.*

| Input | Value used |
|---|---|
| Base repository | **[ASSUMED]** [`GEORGEWWWU/NotchPeninsula`](https://github.com/GEORGEWWWU/NotchPeninsula) (Apache-2.0). See §4.1 for why. |
| Performance budget | **[ASSUMED]** see §5.1: idle ≤ 80 MB private memory, ≤ 0.5 % CPU averaged over 60 s idle, cold start to visible island ≤ 1.5 s, zero extra background processes when voice is off. |
| "HomeAutomate" | Treated as the Home Assistant instance already set up in this folder (`connect-ha.ps1`, `HA_URL`, long-lived token). |
| "Muse" | Meta's **Muse** model family (Muse Spark, Muse Wonder), reached through the **Meta Model API** (§3.3). |

---

## 1. Architecture overview

The fork keeps the upstream host (window, renderer, media, notifications, plugin loader) almost untouched. Everything new ships as **plugins** that use the host's existing `INotchPlugin` / `IWidget` / `IDetailPage` API. That keeps the diff against upstream small, so upstream fixes can still be merged.

```mermaid
flowchart TB
    subgraph Host["Fork of NotchPeninsula (host, minimal changes)"]
        W[Notch window<br/>Win32 + SkiaSharp]
        M[Media controller<br/>SMTC, already built in]
        PL[Plugin loader<br/>plugins\\*.dll]
        S[Settings store<br/>host.GetSetting/SetSetting]
    end

    subgraph Hub["plugins\\Notchy.Hub (one assembly, lazy modules)"]
        CORE[Notchy.Core<br/>shared HttpClient · token vault · poll scheduler · cache]
        HA[Home Assistant module]
        AI[AI module<br/>Claude · Muse adapter]
        TD[Todoist module]
        GM[Gmail module]
        GC[Calendar module]
        FT[Focus timer]
        CB[Clipboard history]
        SC[Screenshot]
    end

    subgraph Voice["plugins\\Notchy.Voice (optional, off by default)"]
        WF[Wispr Flow bridge]
    end

    PL --> Hub
    PL -.optional.-> Voice
    HA & AI & TD & GM & GC --> CORE
    CORE -->|HTTPS| EXT[(Home Assistant · Anthropic · Todoist · Google)]
    CORE --> VAULT[(Windows Credential Manager / DPAPI)]
```

### Components

| Component | Responsibility | Lives in |
|---|---|---|
| **Host** (upstream) | Transparent topmost notch window, spring animations, SMTC media, toasts, plugin loading | fork, `Core/`, `Render/`, `Media/`, `Plugin/` |
| **Notchy.Core** | One shared `HttpClient`, OAuth/token storage, a single timer-wheel scheduler for all polling, small JSON disk cache, logging through the host | `plugins-src/Notchy.Hub/Core/` |
| **Service modules** | One `IWidget` (collapsed pill content) plus one `IDetailPage` (expanded view) per integration. Modules are constructed only when enabled **and** first shown. | `plugins-src/Notchy.Hub/Modules/*` |
| **Notchy.Voice** | Separate plugin so that anything audio-related costs nothing when disabled | `plugins-src/Notchy.Voice/` |

**Why one Hub assembly instead of one plugin per service:** each plugin DLL is loaded and initialised on its own, so eight plugins would mean eight copies of the HTTP stack, JSON options and timers. One assembly with feature flags shares all of that, and modules that are turned off are never instantiated.

---

## 2. Technology stack

| Layer | Choice | Notes |
|---|---|---|
| Runtime | **.NET 10**, `net10.0-windows10.0.19041.0` | Same as upstream. WinRT APIs (clipboard history, `GraphicsCapture`) are available without extra packages. |
| UI | **SkiaSharp** drawing inside host widgets | Inherited from upstream. No WPF or WebView in new code. |
| HTTP / JSON | `System.Net.Http` + `System.Text.Json` **source generators** | No vendor SDKs (Google.Apis, etc.): they add many MB and reflection-heavy code. |
| Secrets | **Windows Credential Manager** (`CredWrite`/`CredRead` P/Invoke) or `ProtectedData` (DPAPI, CurrentUser) | Never plaintext JSON. Move the HA token out of `.env` as part of this. |
| OAuth (Google) | Installed-app flow, **PKCE + loopback redirect** (`http://127.0.0.1:{random}/`), `HttpListener` | ~150 lines, no library. |
| Audio (voice only) | `NAudio.Wasapi` | Already a host dependency, so no new package. |
| Build / CI | GitHub Actions on the fork: build, `dotnet publish` single-file, run memory benchmark (§5.4) | |

**New NuGet packages added by this plan: zero.** Everything above is in the BCL or already referenced by the host.

---

## 3. Integration plan

Every module follows the same contract:

```csharp
// plugins-src/Notchy.Hub/Core/INotchyModule.cs
internal interface INotchyModule : IAsyncDisposable
{
    string Key { get; }                       // "ha", "todoist", ...
    TimeSpan PollInterval { get; }            // TimeSpan.Zero = push / on-demand only
    bool IsConfigured { get; }                // credentials present?
    IWidget CreateWidget(NotchyContext ctx);  // called lazily, first time it is shown
    Task RefreshAsync(CancellationToken ct);  // called by the shared scheduler
}
```

```csharp
// plugins-src/Notchy.Hub/NotchyHubPlugin.cs
public sealed class NotchyHubPlugin : INotchPlugin
{
    public string Id => "dev.notchy.hub";
    public string DisplayName => "Notchy Hub";
    public string Version => "0.1.0";

    public void Initialize(IPluginHost host)
    {
        var ctx = new NotchyContext(host);            // shared HttpClient, vault, scheduler
        foreach (var m in ModuleCatalog.Enabled(host)) // reads feature flags from host settings
            host.RegisterWidget(new LazyWidget(m, ctx)); // real widget built on first Draw()
    }
}
```

### 3.1 Home Assistant ("HomeAutomate")

| | |
|---|---|
| Auth | Long-lived access token (you already have one for the `claude` HA user). Stored in Credential Manager under `Notchy/ha`. |
| API | **WebSocket API** (`/api/websocket`): `auth`, then `subscribe_entities` for a short, user-picked list of entities. State changes are **pushed**, so there is no polling. Commands via `call_service`. REST (`/api/services/...`) as fallback. |
| UI | Pill: one status glyph (e.g. "2 lights on", alarm state). Detail page: 4–8 pinned toggles/scenes. |
| Steps | 1. Settings screen: URL + token, test with `GET /api/`. 2. Entity picker (one-off `get_states`). 3. WebSocket client with reconnect + exponential backoff. 4. Toggle / scene / script buttons. 5. Optional: show HA persistent notifications as host reminders. |
| Notes | Subscribe only to pinned entities: a full `subscribe_events` stream on a busy HA instance is the single biggest CPU risk in this whole plan. HASS.Agent (in `downloads/`) covers the reverse direction (PC sensors → HA) and can run alongside. |

### 3.2 Claude (Anthropic API)

| | |
|---|---|
| Auth | API key from the Anthropic Console, stored in Credential Manager. Headers `x-api-key`, `anthropic-version: 2023-06-01`. |
| API | `POST https://api.anthropic.com/v1/messages` with `"stream": true`; parse SSE `content_block_delta` events and render tokens as they arrive. |
| Models | `claude-haiku-5-5` default for quick questions (fast, cheapest); `claude-sonnet-5-5` selectable for harder prompts. |
| UI | Hotkey opens a one-line prompt in the detail page; answer streams below; "copy" and "send to Todoist" actions. Last 20 exchanges cached on disk, not in memory. |
| Steps | 1. Raw `HttpClient` streaming call. 2. Prompt box with keyboard capture (host has `KeyboardCapture`). 3. Context actions: "ask about clipboard item", "summarise selected email". 4. Usage counter (input/output tokens from the `message_delta` event) shown in settings. |

```csharp
using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
{
    Content = JsonContent.Create(new MessagesRequest(
        Model: "claude-haiku-5-5", MaxTokens: 1024, Stream: true,
        Messages: [new("user", prompt)]), NotchyJson.Default.MessagesRequest)
};
req.Headers.Add("x-api-key", vault.Get("anthropic"));
req.Headers.Add("anthropic-version", "2023-06-01");
using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
await foreach (var delta in Sse.ReadTextDeltas(await res.Content.ReadAsStreamAsync(ct), ct))
    view.Append(delta);   // marshalled to the render thread by the host
```

### 3.3 Muse (Meta Model API)

| | |
|---|---|
| Auth | API key generated at [dev.meta.ai](https://dev.meta.ai/) (self-serve, pay-as-you-go), stored in Credential Manager under `Notchy/meta`. Sent as `Authorization: Bearer <key>`. |
| API | **OpenAI-compatible** Chat Completions at `https://api.meta.ai/v1` (`POST /chat/completions`, `"stream": true`, SSE `choices[0].delta.content`). Meta's own launch post says existing OpenAI-compatible clients work by changing only the base URL and model name. |
| Models | `muse-spark-1.1` as the default (the model named in Meta's launch post). Meta's developer page also lists newer models (Muse Spark 1.3, Muse Wonder); the model ID is a setting, filled from the API's model list (`GET /v1/models`), so a new model needs no code change. |
| Availability | **Check first.** Meta launched the API as a US-only public preview; later reports say more countries were added, but not every model is available everywhere. Phase 5 starts by creating a key from your account and calling `GET /v1/models`. If the API is not open in your country, the module stays disabled and the rest of the AI module is unaffected. |
| UI | Same prompt box as Claude, with a provider switch (Tab key or a chip in the detail page). Optional "ask both" mode that streams the two answers side by side, useful for comparing them. |
| Footprint | No SDK. The OpenAI-compatible format is simple enough for the same ~100-line SSE reader used for Claude, with a different delta parser. |

Both providers sit behind one interface, so the UI never knows which one it is talking to:

```csharp
internal interface IAiProvider
{
    string Name { get; }
    IAsyncEnumerable<string> StreamAsync(string prompt, CancellationToken ct);
}

internal sealed class MuseProvider(HttpClient http, TokenVault vault, NotchySettings s) : IAiProvider
{
    public string Name => "Muse";

    public async IAsyncEnumerable<string> StreamAsync(string prompt, [EnumeratorCancellation] CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.meta.ai/v1/chat/completions")
        {
            Content = JsonContent.Create(new ChatRequest(
                Model: s.MuseModel ?? "muse-spark-1.1", Stream: true,
                Messages: [new("user", prompt)]), NotchyJson.Default.ChatRequest)
        };
        req.Headers.Authorization = new("Bearer", vault.Get("meta"));
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        await foreach (var delta in Sse.ReadOpenAiDeltas(await res.Content.ReadAsStreamAsync(ct), ct))
            yield return delta;
    }
}
```

Because the Meta endpoint speaks the OpenAI format, the same `OpenAiCompatibleProvider` class could later serve any other OpenAI-compatible service by changing only its base URL, at no extra cost.

### 3.3a Ideas taken from Coucou

[Coucou](https://github.com/Louis-CFM/coucou) (MIT code, actively maintained, Mac app plus a Windows port) is the most complete AI-focused notch app found. It is **not** used as the base (see §4.1: its Windows port runs on Tauri/WebView2, which breaks the footprint budget), but several of its AI features are worth reproducing natively. Its code is MIT, so logic may be ported with its copyright notice kept; its **name, Mochi character, icon and sounds are all rights reserved** and must not be reused.

| Coucou feature | How Notchy does it | Cost |
|---|---|---|
| **Claude Code companion**: live view of each session (files read/edited, commands run), a "done" signal, and **Allow / Deny / Always** for permission prompts and answers to Claude's multiple-choice questions from the notch | See §3.3b below | ~0 at idle (one named pipe, no polling) |
| **"Use your subscription" mode**: chat goes through the `claude` CLI you are already signed in to, instead of a paid API key | Optional second Claude backend: spawn `claude -p "<prompt>" --output-format stream-json` and stream its output into the same prompt box. Costs nothing at idle; a short-lived process runs only while answering. The API-key backend (§3.2) stays as the faster default. | ~0 at idle |
| **Provider switch above the chat box** (Claude, Gemini, OpenAI, local Ollama / LM Studio…) | Already covered by `IAiProvider` (§3.3). Ollama and LM Studio both expose OpenAI-compatible endpoints on localhost, so they reuse `OpenAiCompatibleProvider` with a different base URL: one settings entry each, no code. | none |
| **Drop a file on the notch, then ask about it** or paste its path into a running Claude Code session | Host already supports file drop (`IslandDropTarget`, `AcceptsFileDropWhenCollapsed`). Images go to the Messages API as image input, text files as content; "send to session" pastes the path into the session's terminal window. | none at idle |
| **Plan-usage pill** (5-hour and weekly Claude plan limits) | Nice to have, phase 7. Only if a supported way to read the numbers exists; no scraping. | small poll |
| **Global chat hotkey** (`Ctrl+Alt+Space` in Coucou) and a hotkey to jump to the waiting approval | Same two hotkeys, registered by the plugin. | none |
| Offline dictation with a local model (Parakeet, ~650 MB, Mac only so far) | Confirms §6: a local speech model is far over budget for the base app. Stays out. | n/a |

### 3.3b Claude Code companion (approvals in the notch)

Claude Code supports **hooks**: commands it runs on events such as a permission request, a notification, a tool call, or the end of a turn, passing the event as JSON on stdin and reading a decision from the hook's output. Coucou's Mac version uses this with a small hook script and a local socket server (`HookServer.swift`). The Windows equivalent:

```
Claude Code ──runs──▶ notchy-hook.exe ──JSON over named pipe──▶ Notchy.Hub (\\.\pipe\notchy-<user SID>)
      ▲                      │                                        │
      └──── decision JSON ◀──┘◀──────── Allow / Deny / Always ◀───────┘ (user clicks in the notch)
```

1. **`notchy-hook.exe`**: a tiny .NET Native AOT console app (a couple of MB, starts in milliseconds). It reads the event from stdin and forwards it to the pipe.
   - For **notification / tool / stop** events it returns immediately, so Claude Code is never slowed down.
   - For a **permission request** it waits for the user's click and prints the decision in the hook output format. If Notchy is not running, the pipe is busy, or nobody answers within a timeout (default 60 s), it exits without a decision, so Claude Code falls back to its normal prompt in the terminal. **A broken notch must never block a session.**
2. **Pipe security**: the pipe name includes the user's SID and its ACL allows only the current user, so other accounts on the PC cannot read session contents or send fake approvals. Payloads over 1 MB are rejected (Coucou uses the same limit).
3. **Installer step**: a settings button adds the hook entries to `%USERPROFILE%\.claude\settings.json` and a matching "remove" button takes them out. It shows the diff first and **merges** into existing hooks instead of overwriting them.
4. **UI**: one pill per active session (project folder name + current step, e.g. "Editing Program.cs +12 −3"); the approval card shows the tool and the command or file, with Allow / Deny / Always and "Reply in terminal". A host reminder plus sound when a session finishes or is waiting. A tag on the hook payload (Coucou uses `coucou_agent`) lets other agents that support hooks get their own pill later.
5. **Tie-ins with the rest of Notchy**: a finished session can trigger a Home Assistant scene (e.g. desk light pulse); Focus timer can hold "done" notifications until the pomodoro ends, while permission requests still come through.

### 3.4 Todoist

| | |
|---|---|
| Auth | Personal API token (Settings → Integrations → Developer) for personal use. OAuth only if you ever distribute the app. |
| API | Todoist **API v1** (`https://api.todoist.com/api/v1/`). Use the **Sync endpoint with `sync_token`** for incremental updates: after the first full sync, each poll returns only changes. Poll every 2 min while the island is visible, every 10 min otherwise. |
| UI | Pill: count of tasks due today, red dot if overdue. Detail: today + overdue list, tap to complete, quick-add field that accepts Todoist natural-language dates ("tomorrow 9am p1"). |
| Steps | 1. Token + test call. 2. Full sync, cache to disk. 3. Incremental sync. 4. Complete / quick-add. 5. Hook from Focus timer: "start timer on this task". |

### 3.5 Gmail

| | |
|---|---|
| Auth | Google Cloud project you own → OAuth client type "Desktop app" → PKCE + loopback. Scope `gmail.readonly` (add `gmail.modify` only if you want archive / mark-read). Refresh token in Credential Manager. |
| API | `users.messages.list?q=is:unread in:inbox&maxResults=10` once, then `users.history.list?startHistoryId=…` for changes. Fetch only headers with `format=metadata&metadataHeaders=From,Subject`. |
| Polling | 3 min. Gmail push (Pub/Sub) needs a public endpoint, which a desktop app does not have. |
| Notes | Gmail scopes are "restricted". For a personal app used only by you, leaving the consent screen unverified is fine (you will click through a warning once). **While the app is in "Testing" status, Google expires refresh tokens after 7 days**, so set the publishing status to "In production" (still unverified) to avoid weekly re-login. |
| UI | Pill: unread count. Detail: last 5 sender + subject lines; click opens the thread in the browser; optional "summarise with Claude". |

### 3.6 Google Calendar

| | |
|---|---|
| Auth | Same Google client and the same consent flow as Gmail, adding scope `calendar.readonly` (or `calendar.events` for quick-add). One login covers both. |
| API | `events.list` on `primary` with `singleEvents=true&orderBy=startTime`, window now → +24 h; store the `nextSyncToken` and use it for incremental refresh every 5 min. |
| UI | Pill: "Next: 14:30 Standup (in 12 min)". A host reminder 5 min before start with the Meet/Teams link as the action. |

### 3.7 Media control

Already built into the host (SMTC sessions, seek, lyrics, spectrum). Work here is configuration only: decide whether the spectrum analyser stays on (it is the most CPU-hungry built-in feature; the budget in §5.1 assumes it is **off** by default) and make media yield the pill to calendar or timer alerts.

### 3.8 Focus timer

- Pure local module: a `PeriodicTimer` that ticks **once per second only while running**; the widget invalidates once per second, not every frame.
- Pomodoro presets (25/5, 50/10), custom length, optional link to a Todoist task.
- On start: optionally turn on Windows "Do not disturb" (via the user's Focus settings, or simply mute host toasts) and fire an HA scene, e.g. "desk light focus mode".
- On finish: host reminder + sound from the host's sound list; log the session to a small CSV for weekly stats.

### 3.9 Clipboard history (text and image)

Two-tier approach to avoid duplicating what Windows already stores:

1. **If Windows clipboard history (Win+V) is enabled**, read it through WinRT `Clipboard.GetHistoryItemsAsync()` and show it in the notch. No storage of our own.
2. **Otherwise**, use our own listener: `AddClipboardFormatListener` on a message-only window → on `WM_CLIPBOARDUPDATE` store the item.
   - Text: up to 50 items in a JSON file.
   - Images: saved as PNG to `%LOCALAPPDATA%\Notchy\clips\`; only a 96 px thumbnail is decoded into memory, and only while the detail page is open.
   - **Skip** any item that carries the `ExcludeClipboardContentFromMonitorProcessing` or `CanIncludeInClipboardHistory = 0` formats. Password managers set these, and honouring them keeps copied passwords out of history.
   - Pinned items, clear-all, and auto-expiry after 24 h.

### 3.10 Screenshot control

- **Region / window / full screen**: launch the built-in snipping overlay with the `ms-screenclip:` URI. This costs no code to maintain and nothing at idle.
- **Instant full-screen capture** (no UI): `Windows.Graphics.Capture` one-shot or GDI `BitBlt` → PNG into `Pictures\Screenshots`.
- A `FileSystemWatcher` on the screenshots folder shows the newest capture as a thumbnail in the notch with actions: copy, open, drag out (the host already supports drag/drop), "ask Claude about this image" (vision input in the Messages API).

---

## 4. Customization strategy

### 4.1 Choosing the base repository

| Candidate | Stack | License | Verdict |
|---|---|---|---|
| **[NotchPeninsula](https://github.com/GEORGEWWWU/NotchPeninsula)** | .NET 10, Win32 + SkiaSharp + NAudio, ~180 files | Apache-2.0 | **Recommended.** Built explicitly for low memory use (workstation GC, `GC.ConserveMemory=5`, no WebView). Ships a documented C# **DLL plugin API** (`NPS_PluginsAPI.md`, `Plugin/PluginApi.cs`), so most of our work lands outside the host's code. Media and toast handling already done. Active (last push Dec 2026). |
| [V-Notch](https://github.com/w0otdev/V-Notch) | .NET 10, WPF/XAML, ~1,900 files | Apache-2.0 | Backup. More features out of the box (clipboard history, launcher, translation) but a much larger codebase and WPF, which is heavier at idle. No plugin API, so every feature means editing core code. |
| [WinIslands](https://github.com/JudeKwong/WinIslands) | C# | MIT | Large repo, smaller community. Not evaluated in depth. |
| [Coucou](https://github.com/Louis-CFM/coucou) (Windows port) | Rust + TypeScript on **Tauri 2 / WebView2** | MIT (code); name, character, sounds all rights reserved | **Reference, not base.** Strongest AI features of any candidate (Claude Code approvals, multi-provider chat, subscription mode), and it already runs on Windows. Rejected as the base because WebView2 runs its own browser processes, which breaks the "zero extra processes" target and very likely the memory target, and its UI is web code rather than C#. Its AI ideas are reproduced natively in §3.3a–b. |
| [DynamicWin](https://github.com/FlorianButz/DynamicWin) | C# / WPF | CC BY-SA 4.0 | **Rejected.** Its README says the repo only hosts releases and contains no source code; the license is also a content license, unsuitable for code. |

Risks with the recommendation:

- **Docs and UI strings are Chinese.** Plan for an English (and Portuguese, if wanted) localisation pass on the settings screens.
- The author has announced a Rust successor (Wacisland), so upstream may slow down. The plugin-first design limits the damage: if upstream stalls, the fork simply stops merging.

### 4.2 Fork and branch layout

```powershell
gh repo fork GEORGEWWWU/NotchPeninsula --clone --fork-name notchy
```

```powershell
git -C notchy remote -v   # origin = your fork, upstream = GEORGEWWWU/NotchPeninsula
```

```
notchy/                          (fork root)
├─ Core/ Render/ Media/ Plugin/  upstream host: touch as little as possible
├─ plugins-src/                  NEW, all of our code
│  ├─ Notchy.Hub/                Notchy.Hub.csproj, references ../../NotchPeninsula.csproj as compile-only
│  │  ├─ Core/                   NotchyContext, TokenVault, Scheduler, Sse, OAuthLoopback
│  │  └─ Modules/                HomeAssistant/ Claude/ Todoist/ Gmail/ Calendar/ Focus/ Clipboard/ Screenshot/
│  └─ Notchy.Voice/
├─ docs/notchy/                  this plan, ADRs, benchmark results
└─ .github/workflows/notchy.yml  build + publish + memory benchmark
```

Branches:

- `upstream-main`: mirror of upstream, never edited.
- `main`: our product = upstream + host patches + `plugins-src/`.
- `feat/<module>`: one branch per integration, merged into `main` by PR.

### 4.3 Keeping host changes isolated

Allowed host edits, each as its own small commit so it can be re-applied after upstream merges:

1. **Rebrand**: app name, icon, AppUserModelID, update-check URL pointed at your fork (or disabled). Apache-2.0 does not grant trademark rights, so the product must not be called NotchPeninsula.
2. **Remove assets you cannot redistribute.** The upstream sound folder includes files named after third-party apps (`WeChat.wav`, `QQ.wav`, `Telegram.wav`, …) and a QQ icon; their provenance is unclear, so drop them.
3. **Plugin build wiring**: an MSBuild target that copies `plugins-src/*/bin/...` into `plugins\` on publish.
4. **Optional trims, only if measurements justify them**: the Jint JavaScript engine (`JsCompat/`) and the alpha `ModelSensingProtocol` package can be compiled out behind a build flag if unused.

Anything else needed from the host (e.g. a global hotkey hook for a plugin) goes upstream as a PR first; carry it locally only until it lands.

### 4.4 Syncing upstream

```powershell
git fetch upstream; git checkout upstream-main; git merge --ff-only upstream/main
```

```powershell
git checkout main; git merge upstream-main   # conflicts are limited to the commits in §4.3
```

Run monthly, or when upstream tags a release. CI must pass, including the memory benchmark, before the merge lands.

### 4.5 License compliance checklist

- [ ] Keep upstream `LICENSE` (Apache-2.0) and any `NOTICE` file; add our own copyright lines for new files.
- [ ] Add a "modified from NotchPeninsula" notice in the README and the About screen (Apache-2.0 §4(b): modified files must carry prominent notices).
- [ ] Check the licence of `Assets/Brands`-style icons before using any brand logos (Claude, Google, Todoist logos are trademarks; use generic glyphs unless the brand guidelines allow it).
- [ ] Respect each API's terms: Anthropic usage policies; Google API Services User Data Policy (limited use of Gmail data, no storage beyond what is needed); Todoist API terms; no reverse-engineered APIs (see §6).

---

## 5. Performance optimization

### 5.1 Budget **[ASSUMED, replace with your own numbers]**

| Metric | Target | How measured |
|---|---|---|
| Private memory, idle, all modules enabled, voice off | ≤ 80 MB | `Get-Process notchy \| Select PrivateMemorySize64` after 10 min idle |
| Private memory, voice on | ≤ 120 MB | same |
| CPU, idle island collapsed | ≤ 0.5 % averaged over 60 s | `typeperf "\Process(notchy)\% Processor Time"` |
| Cold start → island visible | ≤ 1.5 s | stopwatch log line in host |
| Extra processes | 0 (voice off) | Task Manager |
| Network at idle | ≤ 1 request/min averaged | module scheduler log |

**Phase 0 records upstream's own baseline first.** If upstream already sits close to a target, the target gets renegotiated with real numbers instead of guessed ones.

### 5.2 Techniques

- **Lazy everything.** Modules are created on first display; Google/Anthropic clients are not built until the module is configured and opened. Disabled modules cost one settings read.
- **One scheduler, one `HttpClient`.** All polling goes through a single timer wheel that coalesces wake-ups (e.g. Gmail and Calendar refresh in the same tick). `SocketsHttpHandler` with `PooledConnectionLifetime = 10 min`.
- **Push over poll.** Home Assistant via WebSocket subscriptions; Todoist, Gmail and Calendar via incremental sync tokens so each poll returns kilobytes, not full lists.
- **Visibility-aware intervals.** Poll intervals ×5 when the session is locked, the display is off (`WM_POWERBROADCAST`), or a full-screen app is in front (the host already detects this in `SystemAwareness`).
- **No per-frame work in widgets.** Widgets redraw only when their data changes or once per second (timer). No animations of our own beyond the host's spring transitions.
- **Images on disk, thumbnails in memory.** Clipboard and screenshot images decoded at 96 px, released when the detail page closes.
- **Trimming.** Source-generated `System.Text.Json` contexts (no reflection), `<InvariantGlobalization>` if no locale-specific formatting is needed, and keep upstream's GC settings (`ServerGarbageCollection=false`, `ConserveMemory`).
- **Audio only on demand.** WASAPI capture opens only while push-to-talk is held (§6).

### 5.3 What gets cut first if the budget is exceeded

Following the brief's conflict rule (lightweight wins over optional features), in this order: spectrum visualiser → voice plugin → screenshot watcher → image clipboard (keep text only) → Muse.

### 5.4 CI benchmark

A GitHub Actions job on `windows-latest` launches the published exe with a test profile (mock HTTP server, all modules enabled), waits 5 min, samples memory and CPU for 60 s, and fails the PR if a §5.1 limit is exceeded by more than 10 %. Results are appended to `docs/notchy/bench.csv` so regressions show as a trend.

---

## 6. Optional: Wispr Flow integration

### 6.1 Feasibility

| Route | Feasible? | Cost to footprint | Verdict |
|---|---|---|---|
| **A. Companion mode**: Wispr Flow desktop app (available on Windows) does the dictation; Notchy shows a "listening" indicator and offers a button that triggers Flow's own hotkey | Yes, today | ~0 (no audio code in Notchy) | **Recommended first step.** |
| **B. Official API**: Wispr publishes API docs at [api-docs.wisprflow.ai](https://api-docs.wisprflow.ai/) (audio-to-text, 100+ languages); press material ties API access to its enterprise offering | Depends on whether your account gets API access | Low: WASAPI capture only while key is held, upload, insert text | Do it if access is granted. |
| C. Unofficial reverse-engineered SDK (e.g. `wisprflow-sdk` on GitHub, which patches the desktop client and reuses its session) | Technically | n/a | **Rejected**: likely breaches Wispr's terms and can break on any client update. |
| D. Local speech-to-text fallback (e.g. whisper.cpp) | Yes | High: a model of 75 MB+ on disk and hundreds of MB of RAM while transcribing | Out of budget; only as a separate, opt-in download. |

**Conclusion:** feasible in a lightweight way via route A now, and route B if API access is available. It stays a separate plugin (`Notchy.Voice`), disabled by default, so it never affects the base budget.

### 6.2 Implementation outline (route B)

1. Push-to-talk hotkey registered by the plugin; on key-down open a WASAPI capture (NAudio, already a host dependency) at 16 kHz mono.
2. Stream or buffer the audio; on key-up send it to the Wispr endpoint with the key from the vault.
3. Insert the returned text at the caret with `SendInput` (Unicode), or put it on the clipboard and paste. Optionally route it to Claude ("voice prompt") or Todoist ("voice task").
4. Close the capture device immediately after; no idle audio threads.
5. Notch shows a waveform while recording, using the host's existing spectrum drawing.

---

## 7. Milestones and timeline

Estimates assume one developer working part-time (~15 h/week). Each phase ends with a tagged release and a benchmark entry.

| Phase | Weeks | Deliverables | Exit criteria |
|---|---|---|---|
| **0. Fork and baseline** | 1 | Fork, branch layout, CI build + publish, upstream memory/CPU baseline, rebrand, asset clean-up, English UI strings for settings | Fork builds in CI; baseline numbers recorded; budget confirmed or revised |
| **1. Plugin skeleton and core** | 1–2 | `Notchy.Hub` plugin loading, `NotchyContext`, token vault, scheduler, settings page, lazy widget wrapper | Empty Hub adds ≤ 5 MB to baseline |
| **2. Local modules** | 2 | Focus timer, clipboard history (text + image, two-tier), screenshot actions, media tuning | Budget met with all local modules on |
| **3. Home Assistant** | 1 | WebSocket client, entity picker, toggles/scenes, timer → HA scene hook | Reconnect survives HA restart; no CPU spike on a busy HA instance |
| **4. Productivity APIs** | 3 | Todoist (sync API), Google OAuth (PKCE loopback), Gmail, Calendar, meeting reminders | One Google login serves both; incremental sync verified; tokens survive a reboot and a week |
| **5. AI** | 2–3 | Claude streaming prompt (API key and subscription/CLI backends), Muse via Meta Model API (after the availability check in §3.3), provider switch incl. local Ollama, file drop → ask, context actions (clipboard, email, screenshot) | First token appears in < 1 s on a normal connection; keys never written to disk in plaintext |
| **5b. Claude Code companion** | 1–2 | `notchy-hook.exe` (Native AOT), named-pipe server, session pills, Allow / Deny / Always card, hook install/remove with merge | Claude Code works unchanged with Notchy closed or crashed; approval round-trip < 300 ms; no measurable idle cost |
| **6. Voice (optional)** | 1–2 | Route A companion mode; route B if API access granted | Zero cost when disabled; ≤ 120 MB while recording |
| **7. Hardening and release** | 1–2 | Error states and offline mode, logging, installer or portable zip, README with licence notices, first upstream sync dry-run | 7-day soak test within budget; upstream merge with no conflicts outside §4.3 commits |

**Total: about 13–18 weeks part-time.** Phases 2, 3, 5 and 5b are independent once phase 1 is done and can run in parallel.

---

## 8. Open questions

1. **Muse**: is the Meta Model API open in your country? Check by creating a key at dev.meta.ai (see §3.3).
2. **Performance budget**: accept the numbers in §5.1, or supply your own?
3. **Distribution**: personal use only, or shared with others? Sharing changes the Google OAuth situation (verification becomes necessary for restricted Gmail scopes) and Todoist would need OAuth instead of a personal token.
4. **Wispr Flow**: do you have, or want to request, API access (route B), or is companion mode (route A) enough?

---

### Sources consulted

- NotchPeninsula repo, README, `NotchPeninsula.csproj`, `NPS_PluginsAPI.md`, `Plugin/PluginApi.cs`: https://github.com/GEORGEWWWU/NotchPeninsula
- V-Notch: https://github.com/w0otdev/V-Notch
- WinIslands: https://github.com/JudeKwong/WinIslands
- DynamicWin: https://github.com/FlorianButz/DynamicWin
- Wispr Flow API docs: https://api-docs.wisprflow.ai/ ; developer page: https://wisprflow.ai/developers ; Windows launch: https://www.speechtechmag.com/Articles/News/Speech-Technology-News/Wispr-Launches-Wispr-Flow-for-Windows-168459.aspx
- Coucou (README, Windows port README, `NotchBuddy/Sources/App/HookServer.swift`, license): https://github.com/Louis-CFM/coucou
- Meta Muse / Meta Model API: https://ai.meta.com/blog/introducing-muse-spark-meta-model-api/ ; https://developer.meta.com/ai/resources/blog/build-with-muse-spark/ ; https://dev.meta.ai/
- Unofficial SDK (evaluated and rejected): https://github.com/ThisisShashwat/wisprflow-sdk
