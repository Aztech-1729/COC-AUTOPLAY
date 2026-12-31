<div align="center">

<img src="dotnet/src/CocAutoplay.App/Assets/logo.png" alt="COC-AUTOPLAY" width="88">

# COC-AUTOPLAY

Multi-account Clash of Clans automation for Windows with a native `.NET 10` desktop console, DirectML ONNX vision, live emulator mirroring, and a headless Python engine.

[![dotnet-release](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/dotnet-release.yml/badge.svg)](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/dotnet-release.yml)
[![windows-exe](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/windows-exe.yml/badge.svg)](https://github.com/Aztech-1729/COC-AUTOPLAY/actions/workflows/windows-exe.yml)
[![License: GPL v3+](https://img.shields.io/badge/License-GPLv3%2B-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)
![Python 3.11+](https://img.shields.io/badge/Python-3.11%2B-3776AB?logo=python&logoColor=white)

[Features](#features) · [Quick Start](#quick-start) · [Configuration](#configuration) · [Architecture](#architecture) · [Testing](#testing)

</div>

> [!NOTE]
> Not affiliated with, endorsed by, or connected to Supercell. Clash of Clans is a trademark of Supercell Oy.

> [!WARNING]
> Automation violates Supercell's Terms of Service and may result in temporary or permanent account bans. Use at your own risk.

![COC-AUTOPLAY Desktop Dashboard](readme/dotnet_dashboard.png)

<details>
<summary><strong>More screenshots</strong></summary>

| Live Video | Account Profile |
|---|---|
| ![Live Video](readme/dotnet_live.png) | ![Account Profile](readme/dotnet_account_detail.png) |

| Character Roster | Farms & Diagnostics |
|---|---|
| ![Character Roster](readme/dotnet_account_roster.png) | ![Farms & Diagnostics](readme/dotnet_farms.png) |

| Upgrades & Timers | History & Logs |
|---|---|
| ![Upgrades & Timers](readme/dotnet_upgrades.png) | ![History & Logs](readme/dotnet_history.png) |

| Free Rewards | Settings |
|---|---|
| ![Free Rewards](readme/dotnet_rewards.png) | ![Settings](readme/dotnet_settings.png) |

</details>

---

## Features

- **Desktop Workstation (`.NET 10` + `Avalonia 11`):** Unified control center for accounts, live video streams, farms, diagnostics, upgrade timers, history, settings, and free rewards (`Ctrl+1`–`Ctrl+7`). Profiles hot-reload automatically when added or updated.
- **Zero-ADB Live Mirror:** Direct Win32 `PrintWindow` HWND capture streams running emulator viewports into the multi-account video wall with borderless fullscreen mode (`S` Fill/Fit, `H` hide HUD, `Esc`/`F11` exit).
- **Home, Builder Base & Clan Capital:** Configurable loot ranges (strict minimums, flexible bands, dead-base rules), red-line deployment, siege machines, smart spell timing, hero abilities, star bonuses, Builder Base stages, and Raid Weekend attacks.
- **Upgrades & Walls:** Independent toggles for heroes, buildings, Town Hall, lab, pets, equipment, and walls. Supports walls-only farming and per-resource `only_when_full` triggers (spends Gold or Elixir as soon as either storage hits `99%`).
- **Fail-Closed Safety Guards:** Cancel-only `Confirm Exit`, X-only `Buy Deal?`, zero-gem Shop/Trader checks, `B.O.T.O's Shack` gem-only exclusion, and `FrameWatcher` foreground/popup interrupt recovery.
- **Multi-Account & LDPlayer Hardening:** Optional 1-VM round-robin scheduler with physical RAM gating (`GlobalMemoryStatusEx`) and circuit breakers, atomic `.bak` config self-healing, `30s` safe ADB reconnect, `COCFARM_LD_*` resource tuning, and opt-in Android bloat disabling (protects Chrome WebView, Launcher, GMS, Play Store).
- **Free Rewards (`coc-rewards`):** Built-in `Ctrl+7` tab listing active Supercell voucher links and Store gifts with bundled official icons, strict URL allowlist, redirects disabled, and zero API keys required.
- **Local MCP Server:** Built-in stdlib JSON-RPC 2.0 server (`farmbot mcp`) exposing profile status, logs, pause/resume controls, and SQLite WAL history recall over loopback.

---

## Quick Start

### 1. Emulator
Install [LDPlayer 9/14](https://www.ldplayer.net/), [BlueStacks 5](https://www.bluestacks.com/), or [MuMu Player](https://www.mumuplayer.com/), sign in to Clash of Clans, and set the game language to **English**.

Tested on BlueStacks 5 (`5.22.110.1028`, Android 9), LDPlayer 9 (`9.5.25.0`, Android 9), LDPlayer 14 (`14.0.29.2`, Android 14), and MuMu Player (`6.8.9.0`, Android 15).

### 2. Desktop App (`.NET 10`)

```powershell
dotnet build dotnet\CocAutoplay.sln -c Release
dotnet test dotnet\CocAutoplay.sln --no-build -c Release
dotnet run --project dotnet\src\CocAutoplay.App\CocAutoplay.App.csproj
dotnet publish dotnet\src\CocAutoplay.App\CocAutoplay.App.csproj -c Release -r win-x64 --self-contained false -o dotnet\publish
```

### 3. Python CLI & Headless Engine

```powershell
git clone https://github.com/Aztech-1729/COC-AUTOPLAY.git
cd COC-AUTOPLAY
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -e ".[vision-dml,stream]"
```

```powershell
farmbot run --farm 1                  # Run farm 1 headless
farmbot run --farm 2 --max-attacks 5  # Run 5 attacks on farm 2
farmbot devices                       # List emulators and ADB ports
farmbot inspect                       # Inspect detected loot, cards, and deploy points
farmbot pictures                      # Verify template assets
farmbot mcp                           # Start local MCP stdio server
farmbot gui                           # Legacy PySide6 UI
```

On non-Windows or CPU-only machines, install `pip install -e ".[vision,stream]"`. Settings are documented in [`farmbot.example.toml`](farmbot.example.toml) and [`API.md`](API.md).

---

## Configuration

| Variable | Default | Purpose |
|---|---|---|
| `COCFARM_TACTICAL_MODEL` | `v52` | Enable ONNX building/defense detector |
| `COCFARM_VISION_PROVIDER` | `auto` | ONNX provider (`DmlExecutionProvider` on Windows GPU) |
| `COCFARM_FRAME_WATCHER` | off | Set to `1` for background interrupt watcher |
| `COCFARM_LOG_GOAL_PLAN` | off | Set to `1` to log opt-in goal/reserve planning |
| `COCFARM_DISABLE_HISTORY` | off | Set to `1` to disable local `history.db` writes |
| `COCFARM_LD_MEMORY` | `4096` | LDPlayer RAM in MB (`2048` recommended on 16 GB hosts) |
| `COCFARM_LD_FPS` | `60` | LDPlayer FPS (`15`–`60`; `30` recommended for low CPU) |
| `COCFARM_LD_CPUS` | `2` | LDPlayer CPU cores (`1`–`4`) |
| `COCFARM_LD_DISABLE_BLOAT` | off | Set to `1` to disable verified idle LDPlayer 14 bloat packages |
| `COCFARM_LD_DISABLE_PACKAGES` | unset | Extra comma-separated packages to disable (protected packages refused) |
| `COCFARM_VLM_URL` / `MODEL` / `API_KEY` | unset | Optional OpenAI-compatible vision endpoint (disabled when unset) |
| `COCFARM_WEB_URL` / `TOKEN` | `127.0.0.1:8080` | Local REST API endpoint and key for `farmbot mcp` |
| `COCFARM_HISTORY_DB` | unset | Path to `history.db` for MCP history recall |
| `COCFARM_MCP_ALLOW_REMOTE` | off | Set to `1` only when intentionally targeting a non-loopback host |

---

## Architecture

Both editions live side by side and share `profiles/*.toml`, `instances/`, `history.db`, `templates/`, and `farmbot/assets/*.onnx`.

| Component | Purpose |
|---|---|
| `dotnet/src/CocAutoplay.Core` | TOML profile loader, SQLite WAL `HistoryStore`, scheduler, RAM watchdog |
| `dotnet/src/CocAutoplay.Adb` | LDPlayer/ADB discovery, `scrcpy` stream, touch helpers |
| `dotnet/src/CocAutoplay.Vision` | DirectML `OnnxDetector`, `CardClassifier`, template matcher, OCR |
| `dotnet/src/CocAutoplay.Engine` | Battle executor, card bar mapping, popup safety guards |
| `dotnet/src/CocAutoplay.App` | Avalonia 11 desktop workstation, `PrintWindow` mirror, Free Rewards |
| `farmbot/` | Python farming engine, autonomous tasks, WinRT OCR, REST API, MCP server |

---

## Testing

```powershell
# C# .NET 10 — 447 passed, 0 failed
dotnet build dotnet\CocAutoplay.sln -c Release
dotnet test dotnet\CocAutoplay.sln --no-build -c Release

# Python — ruff clean, locales clean, 2,780 passed, 516 skipped, 0 failed
python -m ruff check .
python packaging/locales.py --check
python -m pytest -n 4 --dist worksteal -q
```

Local runtime state (`profiles/`, `instances/`, `screens/`, `logs/`, `farmbot.toml`, `village.json`, `upgradable.json`, `history.db*`, `attacks.csv`, `dotnet/**/bin`, `dotnet/**/obj`, `dotnet/publish`) is excluded via [`.gitignore`](.gitignore).

---

[Issues](https://github.com/Aztech-1729/COC-AUTOPLAY/issues) · [REST API](API.md) · [MCP Skill](skills/cocfarm-control/SKILL.md) · [License (GPL v3+)](LICENSE) · [Third-Party Notices](THIRD_PARTY_NOTICES.md)
