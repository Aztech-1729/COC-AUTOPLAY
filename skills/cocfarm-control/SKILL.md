---
name: cocfarm-control
description: Inspect status, profiles, redacted logs, and archived history of COCFARM instances over the local MCP stdio server, and pause/resume farms safely when write control is enabled.
---

# COCFARM Control Skill

Use this skill when interacting with COCFARM through `farmbot/mcp_server.py` (stdlib JSON-RPC 2.0 MCP server over stdio).

## Setup Environment Variables

| Variable | Default | Purpose |
| --- | --- | --- |
| `COCFARM_WEB_URL` | `http://127.0.0.1:8080` | Base URL of COCFARM's local REST API (set to match `web.port`, e.g. `http://127.0.0.1:8765`). |
| `COCFARM_WEB_TOKEN` | _(empty)_ | Access token sent in the `X-API-Key` header. Never print, log, or embed it in prompts. |
| `COCFARM_MCP_ALLOW_REMOTE` | _(unset)_ | Must be set to `1` to allow non-loopback URLs. Leave unset so secrets stay on loopback only. |
| `COCFARM_HISTORY_DB` | _(unset)_ | Optional SQLite file path for `HistoryStore` used by `cocfarm_recall_history`. |

Run the server:

```bash
python -m farmbot.mcp_server
```

Enable the REST dashboard in COCFARM (**Advanced → App → Dashboard in a browser** or `[web] enabled = true`). Pause/resume endpoints additionally require `web.api_control = true`.

## Available Tools

| Tool | Backing Endpoint / Source | Arguments |
| --- | --- | --- |
| `cocfarm_status` | `GET /api/v1/status` | `farm?` (int ≥ 1, filters client-side) |
| `cocfarm_list_profiles` | `GET /api/v1/profiles?farm=<id>` | `farm` (int ≥ 1, default `1`) |
| `cocfarm_recent_logs` | `GET /api/v1/logs?farm=<id>&lines=<n>` | `farm` (default `1`), `lines` (`1–500`, default `80`) |
| `cocfarm_pause_farm` | `POST /api/v1/control/{farm}/pause` | `farm` (required int ≥ 1; needs `web.api_control = true`) |
| `cocfarm_resume_farm` | `POST /api/v1/control/{farm}/resume` | `farm` (required int ≥ 1; needs `web.api_control = true`) |
| `cocfarm_recall_history` | `HistoryStore(COCFARM_HISTORY_DB)` | `query?`, `farm?` (str/int), `kind?`, `since?`/`until?` (Unix seconds or ISO 8601), `limit` (`1–200`, default `20`) |

## Safe Operating Rules

1. **Always check status first:** Call `cocfarm_status` (and `cocfarm_recent_logs` if investigating an issue) before issuing `cocfarm_pause_farm` or `cocfarm_resume_farm`.
2. **Keep loopback default:** Never set `COCFARM_MCP_ALLOW_REMOTE=1` unless you explicitly trust the network and transport encryption (HTTPS). Redirects are refused and loopback requests bypass HTTP proxies to protect `X-API-Key`.
3. **Never touch running farms unexpectedly:** Confirm the exact `farm` ID and ask the user before pausing or resuming an active farm.
4. **Least privilege:** Leave `web.api_control = false` when you only need read-only monitoring (`status`, `profiles`, `logs`, `recall_history`).
5. **Treat tool errors cleanly:** Errors return `isError: true` with token values redacted. Do not retry blind control mutations after errors without re-checking `cocfarm_status`.
