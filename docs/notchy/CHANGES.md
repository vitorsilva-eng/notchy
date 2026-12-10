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
- **Not changed yet** (see "Network calls" below).

## Network calls made by the upstream code (review pending)

Found while rebranding; left as-is in phase 0:

| Endpoint | Purpose |
|---|---|
| `api.georgewu.top/nps-dsous/v1/rules` | Remote rules for detecting dead media sessions (built-in fallback exists) |
| `nps.georgewu.top` (`/market`, `/plugins.php`, `/admin/api.php`) | Plugin market (now disabled) |
| `music.163.com`, `c.y.qq.com`, `y.gtimg.cn`, `api.vkeys.cn`, `lrclib.net` | Lyrics and album art lookups |
| `api.github.com/repos/GEORGEWWWU/...`, `gh-proxy.org` mirrors | Update check (now disabled) |

## Baseline (phase 0)

See `bench.csv`. Both runs had media playing, so the media/spectrum path was active; a second
baseline with no media and with the spectrum turned off is still to be taken before the
budget in PLAN.md §5.1 is confirmed.

- **Private memory ≈ 33–36 MB**: well inside the 80 MB target, leaving ~45 MB for the plugins.
- **Working set ≈ 180–225 MB**: mostly shared/GPU-mapped pages (SkiaSharp, D3D). Private memory is
  the number the budget uses.
- **CPU 0.7–1.5 % of all cores with media playing**: above the 0.5 % idle target. Needs the
  no-media measurement before deciding whether upstream itself must be tuned.
