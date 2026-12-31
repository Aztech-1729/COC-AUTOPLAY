<div align="center">

<img src="dotnet/src/CocAutoplay.App/Assets/logo.png" alt="COC-AUTOPLAY — Forged Clash Pro emblem" width="104">

# COC-AUTOPLAY

**Forged Clash Pro — multi-account Clash of Clans automation for Windows with a native `.NET 10` + `Avalonia 11` workstation, 60 FPS zero-ADB live mirror, GPU ONNX DirectML vision, autonomous 1-VM scheduler, SQLite WAL history recall, optional System 2 VLM advisor, and built-in MCP server.**

[![windows-exe](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/windows-exe.yml/badge.svg)](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/windows-exe.yml)
[![pytest](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/pytest.yml/badge.svg)](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/pytest.yml)
[![License: GPL v3+](https://img.shields.io/badge/License-GPLv3%2B-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)
![Avalonia 11](https://img.shields.io/badge/Avalonia-11.3-8B44AC)
![Python 3.11+](https://img.shields.io/badge/Python-3.11%2B-3776AB?logo=python&logoColor=white)
![ONNX DirectML](https://img.shields.io/badge/ONNX%20Runtime-DirectML%20GPU-00B4D8)

[UI Tour](#live-ui-tour--forged-clash-pro) · [What's Live](#whats-shipped-live) · [Benchmarks](#verified-benchmarks) · [Tech Stack](#tech-stack) · [Architecture](#architecture-upgrades-miniskydive-inspired) · [Quick Start](#quick-start) · [MCP & Env Flags](#mcp-server--optional-live-flags)

</div>

> [!NOTE]
> **Not affiliated with, endorsed by, or connected to Supercell.** Clash of Clans is a trademark of Supercell Oy.

> [!WARNING]
> **Using automation breaks Supercell's Terms of Service** and can result in temporary or permanent account bans. Use only at your own risk on accounts you are willing to lose.

---

## Live UI Tour — Forged Clash Pro

Built on **C# `.NET 10` + `Avalonia 11`** under [`dotnet/`](dotnet/CocAutoplay.sln) with a Matte Charcoal & Brushed Brass workstation shell (`CocAutoplay.Core`, `CocAutoplay.Adb`, `CocAutoplay.Vision`, `CocAutoplay.Engine`, `CocAutoplay.App`, `CocAutoplay.Tests`). It shares your existing `profiles/*.toml`, `history.db` SQLite schema, `templates/`, and `farmbot/assets/*.onnx` models directly.

![Forged Clash Pro — Overview Dashboard](readme/dotnet_dashboard.png)

| Live 2×2 Video Wall (`PrintWindow` Mirror) | Account Profile & Real Heroes (`TH 1–19`) |
|---|---|
| ![Forged Clash Pro — Live 2x2 Video Wall](readme/dotnet_live.png) | ![Forged Clash Pro — Account Profile & Heroes](readme/dotnet_account_detail.png) |

| Real Character Roster (198 Troops, Spells, Sieges & Equipment) | Farms, Scheduler & Issue Diagnostics |
|---|---|
| ![Forged Clash Pro — Real Character Roster](readme/dotnet_account_roster.png) | ![Forged Clash Pro — Farms & Scheduler](readme/dotnet_farms.png) |

| Upgrades, Live Timers & Helpers | Multi-DB History & Live Console |
|---|---|
| ![Forged Clash Pro — Upgrades & Timers](readme/dotnet_upgrades.png) | ![Forged Clash Pro — Multi-DB History](readme/dotnet_history.png) |

| Settings & Engine Controls | |
|---|---|
| ![Forged Clash Pro — Settings](readme/dotnet_settings.png) | |

---

## What's Shipped Live

### Desktop Workstation & Autonomous Runtime (`dotnet/`)
- **60 FPS Zero-ADB Live Mirror (`PrintWindow`):** [`NativeWindowCapture.cs`](dotnet/src/CocAutoplay.App/Services/NativeWindowCapture.cs) captures emulator RenderWindow HWNDs directly via `PrintWindow(PW_RENDERFULLCONTENT)` into ping-pong `WriteableBitmap` buffers — zero ADB polling, zero PNG encoding, zero `unsafe` code, works even when occluded behind the Command Center — feeding the **2×2 multi-account live video wall**.
- **Autonomous 1-VM Round-Robin Scheduler & RAM Watchdog:** [`AutonomousScheduler.cs`](dotnet/src/CocAutoplay.Core/AutonomousScheduler.cs) and [`MemoryWatchdog.cs`](dotnet/src/CocAutoplay.Core/MemoryWatchdog.cs) probe physical RAM via `GlobalMemoryStatusEx` and gate launches safely on low-RAM hosts (`MaxConcurrentVms = 1`, `MinFreeRamMb = 2200`, `AutoQuitVmAfterRun = true`) with an exponential per-account circuit breaker (`MaxConsecutiveFailures = 3`, `BaseCooldownMinutes = 10`, up to `8×` backoff). Off by default until explicitly enabled.
- **Clickable Sidebar Account Detail View, Real 198-Sprite Roster & UI Pro:** Selecting any account in the left rail opens [`AccountDetailView.axaml`](dotnet/src/CocAutoplay.App/Views/AccountDetailView.axaml) with **official transparent Town Hall 1–19 renders** (`th1.png`–`th19.png`), **198 official transparent character portraits** (`Assets/characters/` — Heroes, Troops, Spells, Sieges, Pets & Equipment), **TH max hero levels + Top-2 hero gear portraits** on each hero card, a **safe line-preserving TOML Config Editor** (`.bak` backup + atomic save via [`ProfileConfigEditor.cs`](dotnet/src/CocAutoplay.App/Services/ProfileConfigEditor.cs)), a **Smart Upgrade Optimizer** (exact resource deficit + `WALL DUMP` indicator), a live 1 s countdown matrix, and **`instances/<n>/extras.json`** snapshots (Ores, Gems, Raid/League/Ranked/Fancy Medals, Builder Base, Helpers, Magic Items Full, and wrapped Live Alerts). **`FarmsView`** collapses `INFO` items behind `+N info` so all 4 farm cards fit above the fold at `1280×860`.
- **CI Release Workflow & Opt-In Batch Digest:** [`.github/workflows/dotnet-release.yml`](.github/workflows/dotnet-release.yml) builds, tests, and publishes `win-x64` `.exe` artifacts (creating GitHub Releases on `v*` tags). [`farmbot/batch_digest.py`](farmbot/batch_digest.py) formats token-/tag-scrubbed Telegram/Discord batch digests with strict `https://` Discord webhook validation.
- **C# Engine Template, ONNX & Safety Parity (`aed62e9`, `00da25d`, latest):** [`CardBarSlotMapper.cs`](dotnet/src/CocAutoplay.Engine/CardBarSlotMapper.cs), [`CardClassifier.cs`](dotnet/src/CocAutoplay.Vision/CardClassifier.cs) (`coc_cards_v4.onnx` `p50 = 0.026 ms`), DirectML `OrtIoBinding` per-frame `BindInput` fix in [`OnnxDetector.cs`](dotnet/src/CocAutoplay.Vision/OnnxDetector.cs) (`v5_640` DML `p50 = 6.50 ms` vs CPU `45.09 ms`, `~6.9×` faster), aligned button template aliases in [`BattleExecutor.cs`](dotnet/src/CocAutoplay.Engine/BattleExecutor.cs), and [`PopupSafetyGuard.cs`](dotnet/src/CocAutoplay.Engine/PopupSafetyGuard.cs) (`Confirm Exit` Cancel-only, `Buy Deal?` X-only, fail-closed `icons/gem` guard, and `popup_refused` skip of blind `clickReturnHome`).

### Live Clash of Clans Audit Safety Fixes (`eb3ea49`)
- **`Confirm Exit` Cancel-only Guard:** `close_confirm_exit()` ([`farmbot/tasks/village.py`](farmbot/tasks/village.py)) runs **before** generic `buttons/okay` dismissal and taps `buttons/confirm_exit_cancel` only — refusing to tap `Okay` if Cancel isn't visible (so it never quits the game).
- **`Buy Deal?` X-only Guard:** `close_buy_deal()` matches `buttons/buy_deal_title/{raid,gem}` and closes via the nearest red `X` only — never confirming Gem or Raid Medal purchases.
- **Missing Close-X Templates:** Added `templates/buttons/close/{events,magic,shop}.png` plus `templates/buttons/confirm_exit_{title,cancel}.png`, `templates/buttons/buy_deal_title/{raid,gem}.png`, and `templates/trader/{title,free_label}.png`.
- **Opt-in Zero-Gem Claimers & Live Warnings:** Strictly fail-closed helpers in [`farmbot/tasks/trader.py`](farmbot/tasks/trader.py) (`claim_trader_free`, village navigation + zero-gem `T.GEM` check), [`farmbot/tasks/shop.py`](farmbot/tasks/shop.py) (`claim_shop_free`, rejects gem/raid/medal prices), [`farmbot/tasks/single_player.py`](farmbot/tasks/single_player.py) (`play_single_player`, opt-in campaign runner), [`farmbot/tasks/cookbook.py`](farmbot/tasks/cookbook.py) (`attack.cookbook`, fail-closed zero-gem guard), plus `1-Gem Goblin` and `Snow: ON` OCR warnings (`warn_snow`), persistent WinRT OCR (`farmbot/winocr.py`), atomic `farmbot/extras.py`, and `B.O.T.O's Shack` in `GEM_ONLY_BUILDINGS` (OCR-recognized, never auto-upgraded).

### Upstream `BilinP/COCFARM` v1.16–v1.17 Ports (`2c9caf1`, `197f0bf`, `ba5e34a`)
- **Event-Chest Zero-Dark Clamp & Skip Fallback:** Ignores unreadable post-battle `0` Dark Elixir readings when an overlay covers the dark bar (preventing bogus negative gains), and queries `_chest_skip()` directly when `EVENT_CHEST` hides `Skip` ([`farmbot/bot.py`](farmbot/bot.py), [`farmbot/tasks/village.py`](farmbot/tasks/village.py)).
- **`WHITER` Snow Fallback:** Falls back to pure digit-white HSV filtering (`WHITER`, `WHITER_LEAST = 100`) when snow patches or flakes touch loot digits ([`farmbot/text.py`](farmbot/text.py), [`farmbot/tasks/search.py`](farmbot/tasks/search.py)).
- **Dim-Invariant `starbonus`:** Scales `EARNED_LIGHT` against the Battle button's text brightness so dimmed modals don't misread earned stars ([`farmbot/starbonus.py`](farmbot/starbonus.py)).
- **`darkelixir` Detector:** Colour-and-shape scoring for enemy Dark Elixir Storages & Drills, ported from upstream `73888d8` ([`farmbot/darkelixir.py`](farmbot/darkelixir.py)).
- **HSV Lake False-Gravestone Filter:** `_on_water()` skips lake/airship false positives when clearing gravestones ([`farmbot/tasks/village.py`](farmbot/tasks/village.py)).
- **`30s` Safe ADB Reconnect:** Retries dropped connections patiently for `RECONNECT_FOR = 30.0` s (`RECONNECT_EVERY = 3.0` s) once an emulator is open, aborts cleanly on Stop, and skips `kill-server` whenever sibling emulators are online ([`farmbot/device.py`](farmbot/device.py), [`farmbot/bluestacks.py`](farmbot/bluestacks.py)).
- **`hero_waits()` BB Guard & Additional Ports:** Checks the green swap button in Builder Base so map reds/yellows cannot spoof a waiting hero's health bar ([`farmbot/tasks/builder.py`](farmbot/tasks/builder.py)); adds `back_to_rim()` edge clamping ([`farmbot/tasks/attack.py`](farmbot/tasks/attack.py)), emoji-spanning account name masks ([`farmbot/accounts.py`](farmbot/accounts.py)), wait-budgeted popup watching ([`farmbot/game.py`](farmbot/game.py)), `end_when_full` resting logic, and goal-driven reserve/wall-dump planning ([`farmbot/planner.py`](farmbot/planner.py), opt-in via `COCFARM_LOG_GOAL_PLAN=1`).

### Vision, Control & Multi-Account Hardening
- **GPU ONNX Detection (`DirectML`):** `v5_640.onnx` runs at **`10.3 ms` `p50` (Live 1×)** and **`41.1 ms` `p50` (Scout 4×)** on RTX-class Windows GPUs, bundled with `hall_r6.onnx`, `detail52.onnx`, and `coc_cards_v4.onnx` (`~2.3 MB` total).
- **Decoupled `FrameWatcher` & Intruder Guard:** Aborts queued waits in **`15.7 ms` `p50`** on foreground loss, battle end, popup overlay, or stream loss; force-stops `com.android.chrome`, `com.android.vending`, and non-launcher intruders before restarting CoC.
- **Built-in Stdlib MCP Server:** `python -m farmbot mcp` exposes `cocfarm_status`, `cocfarm_list_profiles`, `cocfarm_recent_logs`, `cocfarm_pause_farm`, `cocfarm_resume_farm`, and `cocfarm_recall_history` over JSON-RPC 2.0 stdio with loopback-only defaults.
- **Hero-Only Auto-Stop & Season Pass Auto-Claim:** Pauses cleanly when all heroes are busy/maxed or storages are full, and claims Season/Gold Pass rewards with unchanged-badge cooldown ([`farmbot/tasks/season_pass.py`](farmbot/tasks/season_pass.py)).

---

## Verified Benchmarks

![COC-AUTOPLAY Real Before vs After Benchmarks](readme/before_after_benchmarks.jpg)

### Live Combat & Engine (Windows 11 + LDPlayer 14 + RTX DirectML, `2026-12-29`)

| Metric | Before (`v1.14`, 2 VMs) | After (`main`, 1 VM, no surrender) | Notes |
|---|---:|---:|---|
| **3-Star Rate (TH13)** | `9/14` (`64%`, avg `2.64`) | **`5/5` (`100%`, avg `3.00`)** | Full battles (`n=5`), `0` surrenders |
| **Avg Damage** | `97.4%` | **`100.0%`** | `+19,514` Dark on extra 1-attack run (`98%`) |
| **Avg Dark / Attack** | `+11,338` | **`+11,981`** | `+59,904` Dark across 5 attacks |
| **Tactical 4× Cold / Warm `p50`** | `3,068 ms` / `224 ms` | **`1,599 ms` / `106 ms`** | `76–163 ms` warm (1 VM has more GPU headroom) |
| **Interrupt Abort (`closed_loop_verify`)** | `~2,000 ms` timeout | **`15.7 ms` `p50`** | Instant `threading.Event` wake |
| **False Tutorial Taps** | `1`–`3` per boot | **`0`** | Verified across 3 farms |
| **Errors / Restarts / ADB Kills** | `2 / 2 / 1` (multi-VM) | **`0 / 0 / 0`** | Verified across 3 farms |
| **ONNX Live 1× / Scout 4×** | — | **`10.3 ms` / `41.1 ms` `p50`** | DirectML GPU (`n=10`) |
| **SQLite `HistoryStore`** | Flat JSON/CSV | **`0.087 ms` write / `0.348 ms` recall** | `6/6` live `attack_done` rows persisted |
| **System 2 Advisor / MCP Dispatch** | — | **`0.0018 ms` off / `0.0198 ms` call** | `0.0286 ms` cached hit |
| **Baseline Test Snapshot (`2026-12-29`)** | — | **`152 passed, 0 failed`** | Targeted `pytest` suites + `ruff` + locale checks |

### C# `.NET 10` Phase 4 Optimization Benchmarks (Release, `net10.0`, Same PC)

| Metric | Python / Prior C# Baseline | **C# `.NET 10` (Phase 4)** | Measured Gain |
|---|---:|---:|---|
| **`FrameDiff` `860×672` BGR (`n=200`)** | `10.5 ms` *(Python)* / `2.002 ms` *(scalar C#)* | **`0.114–0.159 ms` (`0 B/op`)** *(turbo `0.070 ms`)* | **`~66–92×` vs Python** · SIMD `Vector256<byte>` |
| **`FrameDiff` `860×672` GRAY (`n=200`)** | `1.057 ms` *(scalar C#)* | **`0.031–0.035 ms` (`0 B/op`)** *(turbo `0.019 ms`)* | **`30×` faster** · `0 B` heap alloc |
| **`OnnxDetector.Detect` Alloc / Frame** | `1,203.4 KB` *(pre-`IoBinding`)* | **`1.74 KB` (`1,784 B`)** | **`708×` less GC alloc** (`OrtValue`/`OrtIoBinding` + LUT) |
| **ONNX DirectML Live 1× (`n=30`, clock-matched)** | `22.80 ms` *(pre-`IoBinding`)* | **`15.78 ms`** *(`min 12.90 ms`, load-dependent)* | **`-30.8%` faster** *(same `avgDet=2.0`)* |
| **ONNX DirectML 4-view (`n=10`, clock-matched)** | `85.32 ms` *(pre-`IoBinding`)* | **`66.06 ms`** *(`min 53.26 ms`)* | **`-22.6%` faster** |
| **`TemplateMatcher.Find` (`860×672` / `48×48`)** | `2,034,092 B/op` (`64.34 ms`) | **`1,216 B/op` (`62.66 ms` / turbo `30.64 ms`)** | **`-99.94%` alloc (`1,673×` less)** via `Cv2.MinMaxLoc` |
| **`ComputeHsvMaskRatio` (`860×672`)** | `3.012 ms` (`936 B/op`) | **`1.528 ms` (`520 B/op`)** *(turbo `0.756 ms`)* | **`1.97×` faster** · `-44.4%` alloc |
| **`LootDigitReader.ParseLootText` (`n=10,000`)** | `1,326.0 ns/op` (`360.8 B/op`) | **`287.7 ns/op` (`0.0 B/op`)** | **`4.61×` faster** · **`0 B` alloc** (`ReadOnlySpan` + `stackalloc`) |
| **`HistoryStore.RecordBattle` (`n=500`)** | `4,944 B/op` (`0.102 ms`) | **`3,168 B/op` (`0.099 ms`)** | **`-35.9%` alloc** · prepared WAL `INSERT` |
| **`HistoryStore.RecallHistory` (`n=100`, 25 hits)** | `0.630 ms` (`16,823 B/op`) | **`0.539 ms` (`12,979 B/op`)** | **`-14.4%` faster** · `-22.8%` alloc |
| **Runtime / Publish Footprint** | `1,139 MB` (`.venv`) | **`141.7 MB`** *(full publish)* | **`8×` smaller** |
| **Automated Tests** | **`2,746+ passed, 0 failed`** *(`pytest`, +115 hardening/API)* | **`457 passed, 0 failed`** *(`xUnit`, `net10.0`)* | **`0` warnings / `0` errors** |

*(FP16 conversion on `1.40 MB` FP32 `v5_640.onnx` offers poor ROI under DirectML because small YOLO models are dispatch-bound rather than VRAM-bandwidth-bound. Use tight `region` ROIs for sub-millisecond `TemplateMatcher.Find` lookups.)*

---

## Tech Stack

![COC-AUTOPLAY Tech Stack](readme/tech_stack.jpg)

| Layer | Technologies |
|---|---|
| **Languages & Runtimes** | **C# / `.NET 10`** (`net10.0`), **Python `3.11+`** (`3.12`), PowerShell (`.ps1` WinRT OCR helpers), HTML/CSS/Vanilla JS |
| **Desktop & Web UI** | **`Avalonia 11.3`** (`Avalonia.Desktop`, `Fluent`, `Inter`) Forged Clash Pro workstation, `PySide6` (`>=6.8`) legacy desktop UI, stdlib `ThreadingHTTPServer` (`127.0.0.1` REST API) |
| **Vision & AI** | **`OpenCvSharp4 4.14`**, `OpenCV 5` (headless), `NumPy 2`, **`OnnxRuntime DirectML 1.24`**, 4 bundled ONNX models (`~2.3 MB`: `v5_640`, `hall_r6`, `detail52`, `coc_cards_v4`) |
| **Capture & OCR** | **Win32 `PrintWindow` HWND mirror** (`WriteableBitmap` ping-pong), `scrcpy` + `PyAV` H.264 stream, Windows Native OCR (`WinRT OcrEngine`), pure-C# `TemplateOcrEngine`, optional `rapidocr-onnxruntime` |
| **Emulator & Control** | LDPlayer 9/14, BlueStacks 5, MuMu Player, multi-instance safe ADB (`30s` reconnect), direct `/dev/input/event*` touch injection, `GlobalMemoryStatusEx` RAM probe |
| **State, Control & QA** | Per-account TOML profiles (`Tomlyn 2.11`), **`Microsoft.Data.Sqlite 10` / `SQLite` WAL `HistoryStore`** + `RollingContext`, stdlib JSON-RPC 2.0 MCP server, **`xUnit`**, **`pytest`** (`xdist`, `testmon`), `ruff` |

---

## Architecture Upgrades (MiniSkydive-Inspired)

Patterns adapted from [`MiG-NJU/MiniSkydive`](https://github.com/MiG-NJU/MiniSkydive) into zero-new-dependency modules (mirrored in `CocAutoplay.Core`):

![What to take from MiniSkydive into COC-AUTOPLAY](readme/miniskydive_upgrades.jpg)

1. **[`farmbot/watcher.py`](farmbot/watcher.py):** Daemon `FrameWatcher` (`foreground_lost`, `battle_ended`, `popup_overlay`, `stream_lost`) + `frame_change_ratio()` + `closed_loop_verify()` with instant interrupt wakeup.
2. **[`farmbot/system2.py`](farmbot/system2.py):** `System2Advisor` (env-configured OpenAI-compatible vision API for Ollama/vLLM/LM Studio/cloud) with action allowlist, coordinate bounds validation, per-hash cooldown cache, hourly cap, `_NoRedirectHandler`, CR/LF key rejection, loopback proxy bypass, and secret scrubbing.
3. **[`farmbot/history_store.py`](farmbot/history_store.py):** Thread-safe 16-event `RollingContext` + WAL SQLite `HistoryStore` (`events` & `battles` tables, parameterized `LIKE` search with escaping, `summary()`, `prune()`).
4. **[`farmbot/mcp_server.py`](farmbot/mcp_server.py) + [`skills/cocfarm-control/SKILL.md`](skills/cocfarm-control/SKILL.md):** Pure-stdlib MCP stdio server wrapping the local REST API (`127.0.0.1` enforced unless `COCFARM_MCP_ALLOW_REMOTE=1`), refusing HTTP redirects and redacting tokens from errors/output.

---

## Quick Start

### 1. Emulator setup
Install [LDPlayer 9/14](https://www.ldplayer.net/), [BlueStacks 5](https://www.bluestacks.com/), or [MuMu Player](https://www.mumuplayer.com/), sign in to Clash of Clans, and **set the game language to English**. *(Each emulator instance uses ~`4 GB` RAM and ~`9–9.5 GB` disk.)*

### 2. Forged Clash Pro Desktop App (`.NET 10` + `Avalonia 11`)

```powershell
dotnet build dotnet\CocAutoplay.sln -c Release
dotnet test dotnet\CocAutoplay.sln --no-build -c Release
dotnet run --project dotnet\src\CocAutoplay.App\CocAutoplay.App.csproj
dotnet publish dotnet\src\CocAutoplay.App\CocAutoplay.App.csproj -c Release -r win-x64 --self-contained false -o dotnet\publish
```

### 3. Python CLI, Headless Runner & MCP Server

```powershell
git clone https://github.com/Aztech-1729/COC-AUTOPLAY.git
cd COC-AUTOPLAY
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -e ".[vision-dml,stream]"
```

```powershell
farmbot gui                  # Legacy PySide6 desktop app
farmbot run --farm 1         # Run farm 1 headless
farmbot run --farm 2 --max-attacks 5
farmbot devices              # List emulator instances and ADB ports
farmbot inspect              # Inspect detected loot, cards, and deploy points
farmbot pictures             # Check template images
farmbot mcp                  # Start the local MCP stdio server
```

> **Note:** On non-Windows or CPU-only setups, install `pip install -e ".[vision,stream]"`. Every setting is documented in [`farmbot.example.toml`](farmbot.example.toml) and [`API.md`](API.md).

---

## MCP Server & Optional Live Flags

| Env Variable | Default | Purpose |
|---|---|---|
| `COCFARM_TACTICAL_MODEL` | `v52` | Enable V5.2 ONNX building/defense detector |
| `COCFARM_VISION_PROVIDER` | `auto` | ONNX provider (`auto` picks `DmlExecutionProvider` on Windows GPU) |
| `COCFARM_FRAME_WATCHER` | off | Set to `1` to enable background foreground interrupt watcher |
| `COCFARM_LOG_GOAL_PLAN` | off | Set to `1` to log opt-in goal/reserve/wall-dump posture (`farmbot/planner.py`) |
| `COCFARM_DISABLE_HISTORY` | off | Set to `1` to disable local `history.db` writes |
| `COCFARM_VLM_URL` | unset | Optional OpenAI-compatible endpoint (e.g. `http://127.0.0.1:11434`) |
| `COCFARM_VLM_MODEL` | unset | Vision model name for System 2 advisor (disabled cleanly if unset) |
| `COCFARM_VLM_API_KEY` | unset | Optional API key (never logged; CR/LF rejected) |
| `COCFARM_VLM_COOLDOWN` | `30.0` | Seconds before re-analyzing the same screen hash |
| `COCFARM_VLM_MAX_CALLS_PER_HOUR` | `20` | Hard hourly cap on System 2 calls |
| `COCFARM_WEB_URL` | `http://127.0.0.1:8080` | Local dashboard REST URL for `farmbot mcp` |
| `COCFARM_WEB_TOKEN` | unset | API token sent via `X-API-Key` header |
| `COCFARM_HISTORY_DB` | unset | Path to `history.db` for `cocfarm_recall_history` |
| `COCFARM_MCP_ALLOW_REMOTE` | off | Set to `1` only if intentionally pointing MCP at a non-loopback host |
| `COCFARM_LD_MEMORY` | `4096` | LDPlayer RAM override (`2048`/`4096`/`8192` MB; recommended `2048` on 16 GB hosts) |
| `COCFARM_LD_FPS` | `60` | LDPlayer FPS override (clamped `15–60`; recommended `30` for low CPU) |
| `COCFARM_LD_CPUS` | `2` | LDPlayer CPU cores override (clamped `1–4`) |
| `COCFARM_LD_DISABLE_BLOAT` | off | Set to `1` to disable 6 verified idle LDPlayer 14 bloat apps (keeps Chrome WebView & GMS) |
| `COCFARM_LD_DISABLE_PACKAGES` | unset | Extra comma-separated Android packages to disable (protected core packages refused) |
| `COC_API_TOKEN` | unset | Official Supercell CoC API Bearer JWT (overrides gitignored `coc_api.toml`) |

---

## Core Game Automation Features

- **Home Village Farming:** Smart loot search (Town Hall defaults or custom Gold/Elixir/Dark ranges), red-line deployment, Siege Machine deployment, smart spell timing (Rage, Freeze, Haste, Heal, Poison, Ice Block), hero abilities, and optional super-troop activation.
- **Upgrades & Auto-Claim:** Separate toggles for heroes, buildings, Town Hall, walls, lab, pets, and Season Pass / Gold Pass reward claiming (with unchanged-badge cooldown). Hero-only mode pauses automatically once all heroes are busy/maxed or storages are full.
- **Builder Base & Clan Capital:** Plays both Builder Base stages (with `hero_waits()` guard), Clock Tower boost, gem mine/elixir cart, and Raid Weekend attacks.
- **Zero-RAM Live Data (Official CoC API + ClashKing v2):** Opt-in `CocApiClient.cs` & `farmbot/coc_api.py` poll live TH, XP, trophies, Oct 2025 `leagueTier ?? league`, clan/war (`/currentwar`, graceful `403 privateWarLog`), Capital Raid Seasons (`/capitalraidseasons`), heroes/equipment/troops/spells/pets, and optional ClashKing historical war stats without launching any emulator — while keeping `village.json` countdown timers and `extras.json` gems/ores/builders untouched.
- **Live Video & Fullscreen Monitor:** 2×2 Win32 `PrintWindow` mirror with per-tile borderless fullscreen window (`Stretch="Fill"` default, `S` Fill/Fit toggle, `H` HUD hide, `Esc`/`F11`/double-click exit) and keyboard focus rings across all views.
- **LDPlayer Hardening:** Automatic healthy `.bak` backup & wipe self-healing (`vms/config/cocfarm_backups/leidian{N}.config.bak`), configurable `COCFARM_LD_{MEMORY,FPS,CPUS}`, opt-in bloat disabling (protects Chrome WebView, Lawnchair, GMS, Play Store), and multi-scale zero-gem Shop/Trader claim safety.
- **Clan & Human Habits:** Fills/requests donations, configurable play hours, breaks, randomized tap habits, Telegram/Windows alerts, and self-recovery on stuck screens or crashes.
- **Tested Emulators:** BlueStacks 5 (`5.22.110.1028`, Android 9), LDPlayer 9 (`9.5.25.0`, Android 9), LDPlayer 14 (`14.0.29.2`, Android 14), MuMu Player (`6.8.9.0`, Android 15).

---

## Repository Hygiene & Testing

```powershell
# C# .NET 10 (457 passed, 0 failed across Core, Adb, Vision, Engine, App)
dotnet build dotnet\CocAutoplay.sln -c Release
dotnet test dotnet\CocAutoplay.sln --no-build -c Release

# Python lint, locale check & full pytest suite (2,682 passed, 516 skipped, 0 failed)
python -m ruff check .
python packaging/locales.py --check
python -m pytest -n 4 --dist worksteal -q
```

Local runtime state (`profiles/`, `instances/`, `screens/`, `logs/`, `farmbot.toml`, `coc_api.toml`, `coc_api_cache.json`, `coc_api_war_cache.json`, `village.json`, `upgradable.json`, `history.db*`, `attacks.csv`, `dotnet/**/bin`, `dotnet/**/obj`, `dotnet/publish`) is excluded via [`.gitignore`](.gitignore) and never committed.

- **Issues & Feature Requests:** [GitHub Issues](https://github.com/Aztech-1729/COC-AUTOPLAY/issues)
- **REST API Reference:** [`API.md`](API.md)
- **MCP Agent Skill:** [`skills/cocfarm-control/SKILL.md`](skills/cocfarm-control/SKILL.md)
- **License & Notices:** Licensed under [GNU GPL v3 or later](LICENSE). Third-party libraries are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
