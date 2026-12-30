<div align="center">

<img src="farmbot/assets/cocfarm.png" alt="COC-AUTOPLAY logo" width="96">

# COC-AUTOPLAY

**Multi-account Clash of Clans automation for Windows powered by GPU ONNX vision, decoupled frame watching, SQLite history recall, an optional System 2 VLM advisor, and a built-in MCP server.**

[![windows-exe](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/windows-exe.yml/badge.svg)](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/windows-exe.yml)
[![pytest](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/pytest.yml/badge.svg)](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/pytest.yml)
[![License: GPL v3+](https://img.shields.io/badge/License-GPLv3%2B-blue.svg)](LICENSE)
![Python 3.11+](https://img.shields.io/badge/Python-3.11%2B-3776AB?logo=python&logoColor=white)
![ONNX DirectML](https://img.shields.io/badge/ONNX%20Runtime-DirectML%20GPU-00B4D8)

[Benchmarks](#-live-benchmarks-before-vs-after) · [Tech Stack](#-tech-stack) · [Architecture](#-architecture-upgrades-miniskydive-inspired) · [Quick Start](#-quick-start) · [MCP & Env Flags](#-mcp-server--optional-live-flags) · [Screenshots](#-ui-tour)

</div>

> [!NOTE]
> **Not affiliated with, endorsed by, or connected to Supercell.** Clash of Clans is a trademark of Supercell Oy.

> [!WARNING]
> **Using automation breaks Supercell's Terms of Service** and can result in temporary or permanent account bans. Use only at your own risk on accounts you are willing to lose.

---

## Live Highlights

- **GPU ONNX Detection (`DirectML`):** `v5_640.onnx` runs at **`10.3 ms` `p50` (Live 1×)** and **`41.1 ms` `p50` (Scout 4×)** on RTX-class Windows GPUs, bundled with `hall_r6.onnx`, `detail52.onnx`, and `coc_cards_v4.onnx` (~`2.3 MB` total).
- **Decoupled `FrameWatcher` & Closed-Loop Verify:** Background daemon watcher detects foreground loss (Chrome, Play Store), battle-end, popup overlays, and stream loss — aborting queued waits in **`15.7 ms` `p50`** instead of blocking timeouts (`farmbot/watcher.py`).
- **System 1 + System 2 Split:** Keeps **`~10–41 ms` local ONNX** for all live combat (`System 1`), with an optional OpenAI-compatible VLM advisor (`System 2`) that wakes only on `unknown_popup`, `ocr_failure`, `stuck_screen`, or `chrome_intruder` (`farmbot/system2.py`).
- **Rolling Context + SQLite WAL History:** Hot 16-event ring buffer + persistent `history.db` with parameterized `recall_history()`, battle aggregation, and automatic retention pruning (`farmbot/history_store.py`).
- **Built-In Stdlib MCP Server:** Run `python -m farmbot mcp` to expose safe tools (`cocfarm_status`, `cocfarm_list_profiles`, `cocfarm_recent_logs`, `cocfarm_pause_farm`, `cocfarm_resume_farm`, `cocfarm_recall_history`) over JSON-RPC 2.0 stdio with loopback-only security by default (`farmbot/mcp_server.py`, [`skills/cocfarm-control/SKILL.md`](skills/cocfarm-control/SKILL.md)).
- **Hardened Multi-Account Operation:**
  - Safe multi-instance ADB recovery — skips `kill-server` whenever sibling emulators are online (`farmbot/device.py`).
  - Force-stops `com.android.chrome`, `com.android.vending`, and non-launcher foreground intruders before restarting the game (`farmbot/bot.py`).
  - Foreground checks inside `start_search()` and `_open_list()`, plus removal of premature loading-screen tutorial-arrow false taps.
  - Hero-only auto-stop (pauses cleanly when all heroes are busy/maxed or Dark & Elixir are full) and **Season Pass / Gold Pass auto-claim** with unchanged-badge cooldown (`farmbot/tasks/season_pass.py`).

---

## Live Benchmarks (Before vs After)

![COC-AUTOPLAY Real Before vs After Benchmarks](readme/before_after_benchmarks.jpg)

Measured live on **Windows 11 + LDPlayer 14 + RTX DirectML** (`2026-12-29`):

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
| **Automated Test Suite** | — | **`152 passed, 0 failed`** | Targeted suites + `ruff` + locale checks clean |

---

## C# (.NET 10 + Avalonia 11) Edition (`dotnet/`)

A clean 6-project native C# rewrite lives alongside Python under [`dotnet/`](dotnet/CocAutoplay.sln) (`CocAutoplay.Core`, `CocAutoplay.Adb`, `CocAutoplay.Vision`, `CocAutoplay.Engine`, `CocAutoplay.App`, `CocAutoplay.Tests`). It reuses your existing `profiles/*.toml`, `history.db` SQLite schema, `templates/`, and `farmbot/assets/*.onnx` models directly.

### Verified Performance & Optimization Benchmarks (Release, `net10.0`, Same PC)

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
| **Automated Tests** | `152 passed` (`pytest`) | **`269 passed, 0 failed` (`xUnit`, `4s`)** | **`0` warnings / `0` errors** |

*(Notes: FP16 conversion on `1.40 MB` FP32 `v5_640.onnx` offers poor ROI under DirectML because small YOLO models are CPU-to-GPU dispatch-bound rather than VRAM-bandwidth-bound; real FP16 gains require CUDA/TensorRT EP. Full-frame `Cv2.MatchTemplate` dominates `TemplateMatcher.Find` latency — use tight `region` ROIs for sub-millisecond template lookups.)*

### Phase 4 Highlights
- **Zero-copy Vision (`CocAutoplay.Vision`):** `OrtValue`/`OrtIoBinding` + `ORT_ENABLE_ALL`, LUT BGR→RGB planar transpose, sequential L1-cache-friendly YOLO decoding, `Vector256<byte>` SIMD `FrameDiff`, ref-counted zero-clone `TemplateMatcher` (`Cv2.MinMaxLoc` + `[ThreadStatic]` scratch `Mat`s + `FindBest` early exit), `ReadOnlySpan<char>`/`stackalloc` `LootDigitReader`, single-pass zero-LINQ `BasePlanner` + `EstimateCornerThreat`, and pure-C# `TemplateOcrEngine` (zero PowerShell).
- **Hardened Core (`CocAutoplay.Core`):** Prepared `_insertEventCmd` & `_insertBattleCmd`, atomic single-transaction WAL `RecordEventsBatch`, `PRAGMA cache_size=-8000` / `temp_store=MEMORY`, copy-on-write `FrameWatcher` subscribers, and zero-LINQ `BuildSharedContext` + `ArrayPool` bounded HTTP reads in `System2Advisor`.
- **Lean Engine (`CocAutoplay.Engine`):** Zero-alloc `AttackTask.BuildPlan` + `ComputeEntryConfidence`, single-pass `PartitionCards`, adaptive battle poll pacing, defense-in-depth `fullNoSurrender`, and per-phase `RoundOutcome` timing telemetry in `VillageCycle`.

| Dashboard (`Forged Clash Pro`) | Live 2×2 Video Wall |
|---|---|
| ![C# Avalonia Dashboard](readme/dotnet_dashboard.png) | ![C# Avalonia Live Wall](readme/dotnet_live.png) |

| Farms & Issue Diagnostics | Multi-DB History & Live Console |
|---|---|
| ![C# Avalonia Farms](readme/dotnet_farms.png) | ![C# Avalonia History](readme/dotnet_history.png) |

| Upgrades & Hero Status | Settings (`SCRCPY READY`) |
|---|---|
| ![C# Avalonia Upgrades](readme/dotnet_upgrades.png) | ![C# Avalonia Settings](readme/dotnet_settings.png) |

```powershell
dotnet build dotnet\CocAutoplay.sln -c Release
dotnet test dotnet\CocAutoplay.sln --no-build -c Release
dotnet run --project dotnet\src\CocAutoplay.App\CocAutoplay.App.csproj
dotnet publish dotnet\src\CocAutoplay.App\CocAutoplay.App.csproj -c Release -r win-x64 --self-contained false -o dotnet\publish
```

---

## Tech Stack

![COC-AUTOPLAY Tech Stack](readme/tech_stack.jpg)

| Layer | Technologies |
|---|---|
| **Language & Runtime** | Python `3.12` (`>=3.11`), PowerShell (`.ps1` WinRT OCR helpers), HTML/CSS/Vanilla JS |
| **Desktop & Web UI** | `PySide6` (`6.12`), `PySide6-Fluent-Widgets`, frameless Aurora Glass UI, stdlib `ThreadingHTTPServer` (`127.0.0.1` REST API & dashboard) |
| **Vision & AI** | `OpenCV 5.1` (headless), `NumPy 2.5`, `ONNX Runtime DirectML 1.24`, 4 bundled ONNX models (~`2.3 MB`: `v5_640`, `hall_r6`, `detail52`, `coc_cards_v4`) |
| **OCR & Video** | Windows Native OCR (`WinRT OcrEngine`), template matching, `scrcpy` + `PyAV 19` H.264 stream, optional `rapidocr-onnxruntime` |
| **Emulator & Control** | LDPlayer 9/14, BlueStacks 5, MuMu Player, multi-instance safe ADB, direct `/dev/input/event*` touchscreen injection |
| **State, Control & QA** | Per-account TOML profiles, `SQLite` WAL `HistoryStore` + `RollingContext`, stdlib JSON-RPC 2.0 MCP server, `pytest` (`xdist`, `testmon`), `ruff` |

---

## Architecture Upgrades (MiniSkydive-Inspired)

Patterns adapted from [`MiG-NJU/MiniSkydive`](https://github.com/MiG-NJU/MiniSkydive) into zero-new-dependency Python modules:

![What to take from MiniSkydive into COC-AUTOPLAY](readme/miniskydive_upgrades.jpg)

1. **[`farmbot/watcher.py`](farmbot/watcher.py):** Daemon `FrameWatcher` (`foreground_lost`, `battle_ended`, `popup_overlay`, `stream_lost`) + `frame_change_ratio()` + `closed_loop_verify()` with instant interrupt wakeup.
2. **[`farmbot/system2.py`](farmbot/system2.py):** `System2Advisor` (env-configured OpenAI-compatible vision API for Ollama/vLLM/LM Studio/cloud) with action allowlist, coordinate bounds validation, per-hash cooldown cache, hourly cap, `_NoRedirectHandler`, CR/LF key rejection, loopback proxy bypass, and secret scrubbing.
3. **[`farmbot/history_store.py`](farmbot/history_store.py):** Thread-safe 16-event `RollingContext` + WAL SQLite `HistoryStore` (`events` & `battles` tables, parameterized `LIKE` search with escaping, `summary()`, `prune()`).
4. **[`farmbot/mcp_server.py`](farmbot/mcp_server.py) + [`skills/cocfarm-control/SKILL.md`](skills/cocfarm-control/SKILL.md):** Pure-stdlib MCP stdio server wrapping the local REST API (`127.0.0.1` enforced unless `COCFARM_MCP_ALLOW_REMOTE=1`), refusing HTTP redirects and redacting tokens from errors/output.

---

## Quick Start

### 1. Emulator setup
Install [LDPlayer 9/14](https://www.ldplayer.net/), [BlueStacks 5](https://www.bluestacks.com/), or [MuMu Player](https://www.mumuplayer.com/), sign in to Clash of Clans, and **set the game language to English**. *(Each emulator instance uses ~`4 GB` RAM and ~`9–9.5 GB` disk.)*

### 2. Run from source (Windows)

```powershell
git clone https://github.com/Aztech-1729/COC-AUTOPLAY.git
cd COC-AUTOPLAY
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -e ".[vision-dml,stream]"
```

```powershell
farmbot gui                  # Open the desktop app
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

---

## Core Game Automation Features

- **Home Village Farming:** Smart loot search (Town Hall defaults or custom Gold/Elixir/Dark ranges), red-line deployment, Siege Machine deployment, smart spell timing (Rage, Freeze, Haste, Heal, Poison, Ice Block), hero abilities, and optional super-troop activation.
- **Upgrades & Auto-Claim:** Separate toggles for heroes, buildings, Town Hall, walls, lab, pets, and Season Pass / Gold Pass reward claiming (with unchanged-badge cooldown). Hero-only mode pauses automatically once all heroes are busy/maxed or storages are full.
- **Builder Base & Clan Capital:** Plays both Builder Base stages, Clock Tower boost, gem mine/elixir cart, and Raid Weekend attacks.
- **Clan & Human Habits:** Fills/requests donations, configurable play hours, breaks, randomized tap habits, Telegram/Windows alerts, and self-recovery on stuck screens or crashes.
- **Tested Emulators:** BlueStacks 5 (`5.22.110.1028`, Android 9), LDPlayer 9 (`9.5.25.0`, Android 9), LDPlayer 14 (`14.0.29.2`, Android 14), MuMu Player (`6.8.9.0`, Android 15).

---

## UI Tour

![COC-AUTOPLAY Dashboard](readme/dashboard.png)

| Farms | Loot Search |
|---|---|
| ![Farms page](readme/farms.png) | ![Home village settings](readme/home_village.png) |

| Attacking | Upgrades |
|---|---|
| ![Attack settings](readme/attacking.png) | ![Upgrade settings](readme/upgrades.png) |

| History | When to Play |
|---|---|
| ![History page](readme/history.png) | ![When to play page](readme/when_to_play.png) |

| Like a Person | Alerts |
|---|---|
| ![Like a person page](readme/like_a_person.png) | ![Alerts settings](readme/alerts.png) |

---

## Repository Hygiene & Testing

```powershell
python -m ruff check .
python packaging/locales.py --check
python -m pytest -o addopts="" -q tests/test_watcher.py tests/test_system2.py tests/test_history_store.py tests/test_mcp_server.py tests/test_cli_mcp.py tests/test_bot_miniskydive_hooks.py
```

Local runtime state (`profiles/`, `instances/`, `screens/`, `logs/`, `farmbot.toml`, `village.json`, `upgradable.json`, `history.db*`, `attacks.csv`) is excluded via [`.gitignore`](.gitignore) and never committed.

- **Issues & Feature Requests:** [GitHub Issues](https://github.com/Aztech-1729/COC-AUTOPLAY/issues)
- **REST API Reference:** [`API.md`](API.md)
- **MCP Agent Skill:** [`skills/cocfarm-control/SKILL.md`](skills/cocfarm-control/SKILL.md)
- **License & Notices:** Licensed under [GNU GPL v3 or later](LICENSE). Third-party libraries are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
