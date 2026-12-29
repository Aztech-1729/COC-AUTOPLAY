"""Minimal stdlib MCP stdio server wrapping COCFARM's local Agent REST API.

Speaks JSON-RPC 2.0 over stdin/stdout with zero third-party dependencies.
Environment variables:
- ``COCFARM_WEB_URL``: Base URL of the local dashboard API (default ``http://127.0.0.1:8080``).
- ``COCFARM_WEB_TOKEN``: Access token sent in ``X-API-Key`` (never logged or returned).
- ``COCFARM_MCP_ALLOW_REMOTE``: Set to ``1`` to allow non-loopback ``COCFARM_WEB_URL``.
- ``COCFARM_HISTORY_DB``: Optional path to the SQLite database used by ``HistoryStore``.
"""

from __future__ import annotations

import ipaddress
import json
import logging
import math
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
from collections.abc import Callable
from datetime import datetime
from pathlib import Path
from typing import Any, TextIO

from farmbot import __version__

log = logging.getLogger(__name__)

JSONRPC_VERSION = "2.0"
PROTOCOL_VERSION = "2024-11-05"
SERVER_INFO = {"name": "cocfarm-mcp", "version": __version__}

DEFAULT_WEB_URL = "http://127.0.0.1:8080"
DEFAULT_TIMEOUT = 10.0
MAX_RESPONSE_BYTES = 2 * 1024 * 1024
MAX_STDIO_LINE_BYTES = 1_000_000
MAX_LOG_LINES = 500
MAX_HISTORY_LIMIT = 200
MAX_QUERY_LEN = 200
MAX_KIND_LEN = 64
MAX_TIME_LEN = 64

ENV_WEB_URL = "COCFARM_WEB_URL"
ENV_WEB_TOKEN = "COCFARM_WEB_TOKEN"
ENV_ALLOW_REMOTE = "COCFARM_MCP_ALLOW_REMOTE"
ENV_HISTORY_DB = "COCFARM_HISTORY_DB"

# JSON-RPC 2.0 standard error codes.
ERR_PARSE = -32700
ERR_INVALID_REQUEST = -32600
ERR_METHOD_NOT_FOUND = -32601
ERR_INVALID_PARAMS = -32602
ERR_INTERNAL = -32603


class RestClientError(RuntimeError):
    """Raised when a REST API call fails or is rejected before sending."""


class _NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    """Refuse HTTP redirects so ``X-API-Key`` can never be forwarded elsewhere."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise RestClientError(f"Refusing HTTP redirect ({code})")


def _redact(text: str, token: str) -> str:
    """Replace any occurrence of ``token`` (raw or URL-encoded) with ``[REDACTED]``."""
    out = text
    if token:
        out = out.replace(token, "[REDACTED]")
        encoded = urllib.parse.quote(token, safe="")
        if encoded and encoded != token:
            out = out.replace(encoded, "[REDACTED]")
    return out


def is_loopback_host(hostname: str) -> bool:
    """Return True only for ``localhost`` or standard IP loopback addresses."""
    host = hostname.strip().lower().rstrip(".")
    if not host:
        return False
    if host == "localhost":
        return True
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        return False


def validate_base_url(url: str, *, allow_remote: bool = False) -> tuple[str, bool]:
    """Validate and normalize ``COCFARM_WEB_URL``.

    Returns ``(normalized_base_url, is_loopback)``. Raises ``ValueError`` on
    unsupported schemes, embedded credentials, query/fragment components,
    invalid ports, or non-loopback hosts when ``allow_remote`` is False.
    """
    cleaned = url.strip().rstrip("/")
    if not cleaned:
        raise ValueError(f"{ENV_WEB_URL} must not be empty")
    if any(ch.isspace() or ord(ch) < 0x20 for ch in cleaned):
        raise ValueError(f"{ENV_WEB_URL} must not contain whitespace or control characters")
    parsed = urllib.parse.urlsplit(cleaned)
    if parsed.scheme not in ("http", "https"):
        raise ValueError(f"{ENV_WEB_URL} scheme must be http or https")
    if parsed.username is not None or parsed.password is not None:
        raise ValueError(f"{ENV_WEB_URL} must not contain embedded credentials")
    if parsed.query or parsed.fragment:
        raise ValueError(f"{ENV_WEB_URL} must not contain a query string or fragment")
    hostname = parsed.hostname
    if not hostname:
        raise ValueError(f"{ENV_WEB_URL} must include a hostname")
    # Force port validation (raises ValueError on non-numeric or out-of-range ports).
    _ = parsed.port
    loopback = is_loopback_host(hostname)
    if not loopback and not allow_remote:
        raise ValueError(
            f"Refusing non-loopback {ENV_WEB_URL} host {hostname!r}; "
            f"set {ENV_ALLOW_REMOTE}=1 to allow remote URLs"
        )
    return cleaned, loopback


def _build_opener(*, bypass_proxy: bool) -> urllib.request.OpenerDirector:
    handlers: list[urllib.request.BaseHandler] = [_NoRedirectHandler()]
    if bypass_proxy:
        handlers.append(urllib.request.ProxyHandler({}))
    return urllib.request.build_opener(*handlers)


class RestClient:
    """Thin stdlib HTTP client for COCFARM's local Agent REST API."""

    def __init__(
        self,
        base_url: str = DEFAULT_WEB_URL,
        token: str = "",
        *,
        timeout: float = DEFAULT_TIMEOUT,
        allow_remote: bool = False,
        opener: Callable[..., Any] | None = None,
    ) -> None:
        if "\r" in token or "\n" in token:
            raise ValueError(f"{ENV_WEB_TOKEN} must not contain newlines")
        if timeout <= 0:
            raise ValueError("timeout must be positive")
        self.base_url, self.is_loopback = validate_base_url(base_url, allow_remote=allow_remote)
        self._token = token.strip()
        self.timeout = float(timeout)
        self._opener = opener if opener is not None else _build_opener(bypass_proxy=self.is_loopback).open

    def __repr__(self) -> str:
        tok_state = "(set)" if self._token else "(unset)"
        return f"RestClient(base_url={self.base_url!r}, token={tok_state})"

    @property
    def has_token(self) -> bool:
        return bool(self._token)

    def redact(self, text: str) -> str:
        return _redact(text, self._token)

    @classmethod
    def from_env(cls, env: dict[str, str] | os._Environ[str] | None = None) -> RestClient:
        source = os.environ if env is None else env
        url = source.get(ENV_WEB_URL) or DEFAULT_WEB_URL
        token = source.get(ENV_WEB_TOKEN) or ""
        allow_remote = source.get(ENV_ALLOW_REMOTE, "").strip() == "1"
        return cls(url, token, allow_remote=allow_remote)

    def request(
        self,
        method: str,
        path: str,
        *,
        params: dict[str, Any] | None = None,
        body: dict[str, Any] | None = None,
    ) -> Any:
        if not path.startswith("/") or path.startswith("//"):
            raise RestClientError("API path must be a single-slash relative path")
        if any(ch in path for ch in ("\r", "\n", "\\")):
            raise RestClientError("API path contains invalid characters")
        url = self.base_url + path
        if params:
            query = urllib.parse.urlencode(
                {k: v for k, v in params.items() if v is not None},
                doseq=False,
            )
            if query:
                url = f"{url}?{query}"

        headers: dict[str, str] = {"Accept": "application/json"}
        if self._token:
            headers["X-API-Key"] = self._token
        data: bytes | None = None
        if body is not None:
            headers["Content-Type"] = "application/json"
            data = json.dumps(body).encode("utf-8")

        req = urllib.request.Request(url, data=data, headers=headers, method=method.upper())
        try:
            with self._opener(req, timeout=self.timeout) as resp:
                raw = resp.read(MAX_RESPONSE_BYTES + 1)
        except urllib.error.HTTPError as exc:
            detail = self._format_http_error(exc)
            raise RestClientError(f"HTTP {exc.code}: {detail}") from None
        except RestClientError as exc:
            raise RestClientError(self.redact(str(exc))) from None
        except (urllib.error.URLError, TimeoutError, OSError, ValueError) as exc:
            reason = getattr(exc, "reason", exc)
            raise RestClientError(f"Request failed: {self.redact(str(reason))}") from None

        if len(raw) > MAX_RESPONSE_BYTES:
            raise RestClientError("Response exceeded maximum allowed size")
        text = raw.decode("utf-8", errors="replace")
        try:
            return json.loads(text)
        except ValueError:
            raise RestClientError("Invalid JSON response from COCFARM API") from None

    def _format_http_error(self, exc: urllib.error.HTTPError) -> str:
        detail = ""
        try:
            raw = exc.read(MAX_RESPONSE_BYTES)
            decoded = raw.decode("utf-8", errors="replace").strip()
            if decoded:
                try:
                    payload = json.loads(decoded)
                    if isinstance(payload, dict):
                        detail = str(payload.get("error") or payload.get("message") or decoded)
                    else:
                        detail = decoded
                except ValueError:
                    detail = decoded
        except Exception:
            detail = ""
        if not detail:
            detail = str(exc.reason or "request error")
        return self.redact(detail[:400])


TOOLS: list[dict[str, Any]] = [
    {
        "name": "cocfarm_status",
        "description": "Read live farm status, state, loot tiles, and builders from GET /api/v1/status.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "farm": {
                    "type": "integer",
                    "minimum": 1,
                    "description": "Optional farm ID to filter status output.",
                }
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "cocfarm_list_profiles",
        "description": "List saved account profiles and the active profile via GET /api/v1/profiles.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "farm": {
                    "type": "integer",
                    "minimum": 1,
                    "default": 1,
                    "description": "Farm ID (default 1).",
                }
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "cocfarm_recent_logs",
        "description": "Read redacted recent log lines from GET /api/v1/logs.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "farm": {
                    "type": "integer",
                    "minimum": 1,
                    "default": 1,
                    "description": "Farm ID (default 1).",
                },
                "lines": {
                    "type": "integer",
                    "minimum": 1,
                    "maximum": MAX_LOG_LINES,
                    "default": 80,
                    "description": f"Number of recent lines (1-{MAX_LOG_LINES}, default 80).",
                },
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "cocfarm_pause_farm",
        "description": "Pause a running farm after its current action via POST /api/v1/control/{farm}/pause (requires web.api_control=true).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "farm": {
                    "type": "integer",
                    "minimum": 1,
                    "description": "Farm ID to pause.",
                }
            },
            "required": ["farm"],
            "additionalProperties": False,
        },
    },
    {
        "name": "cocfarm_resume_farm",
        "description": "Resume a paused farm via POST /api/v1/control/{farm}/resume (requires web.api_control=true).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "farm": {
                    "type": "integer",
                    "minimum": 1,
                    "description": "Farm ID to resume.",
                }
            },
            "required": ["farm"],
            "additionalProperties": False,
        },
    },
    {
        "name": "cocfarm_recall_history",
        "description": "Recall archived farm events from COCFARM_HISTORY_DB via HistoryStore.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "query": {
                    "type": "string",
                    "maxLength": MAX_QUERY_LEN,
                    "description": "Optional substring filter across event text/metadata.",
                },
                "farm": {
                    "type": ["string", "integer"],
                    "description": "Optional farm identifier filter (e.g. '1', 'farm1', or 1).",
                },
                "kind": {
                    "type": "string",
                    "maxLength": MAX_KIND_LEN,
                    "description": "Optional event kind filter.",
                },
                "since": {
                    "type": ["number", "string"],
                    "description": "Optional lower bound timestamp (Unix seconds or ISO 8601 string).",
                },
                "until": {
                    "type": ["number", "string"],
                    "description": "Optional upper bound timestamp (Unix seconds or ISO 8601 string).",
                },
                "limit": {
                    "type": "integer",
                    "minimum": 1,
                    "maximum": MAX_HISTORY_LIMIT,
                    "default": 20,
                    "description": f"Max events to return (1-{MAX_HISTORY_LIMIT}, default 20).",
                },
            },
            "additionalProperties": False,
        },
    },
]

_TOOL_NAMES = frozenset(tool["name"] for tool in TOOLS)


def _rpc_result(msg_id: Any, result: dict[str, Any]) -> dict[str, Any]:
    return {"jsonrpc": JSONRPC_VERSION, "id": msg_id, "result": result}


def _rpc_error(msg_id: Any, code: int, message: str) -> dict[str, Any]:
    return {
        "jsonrpc": JSONRPC_VERSION,
        "id": msg_id,
        "error": {"code": code, "message": message},
    }


def _tool_ok(payload: Any, *, token: str = "") -> dict[str, Any]:
    text = _redact(json.dumps(payload, indent=2, ensure_ascii=False, default=str), token)
    return {"content": [{"type": "text", "text": text}], "isError": False}


def _tool_error(message: str, *, token: str = "") -> dict[str, Any]:
    return {"content": [{"type": "text", "text": _redact(message, token)}], "isError": True}


def _check_allowed_keys(args: dict[str, Any], allowed: set[str]) -> None:
    extra = sorted(set(args) - allowed)
    if extra:
        raise ValueError(f"Unexpected argument(s): {', '.join(extra)}")


def _require_int(args: dict[str, Any], key: str, *, default: int | None = None,
                 minimum: int = 1, maximum: int | None = None) -> int:
    if key not in args:
        if default is None:
            raise ValueError(f"'{key}' is required")
        value = default
    else:
        value = args[key]
    if type(value) is not int:
        raise ValueError(f"'{key}' must be an integer")
    if value < minimum:
        raise ValueError(f"'{key}' must be >= {minimum}")
    if maximum is not None and value > maximum:
        raise ValueError(f"'{key}' must be <= {maximum}")
    return value


def _optional_int(args: dict[str, Any], key: str, *, minimum: int = 1) -> int | None:
    if key not in args or args[key] is None:
        return None
    return _require_int(args, key, minimum=minimum)


def _optional_str(args: dict[str, Any], key: str, *, max_len: int) -> str | None:
    if key not in args or args[key] is None:
        return None
    value = args[key]
    if not isinstance(value, str):
        raise ValueError(f"'{key}' must be a string")
    value = value.strip()
    if not value:
        raise ValueError(f"'{key}' must not be empty")
    if len(value) > max_len:
        raise ValueError(f"'{key}' must be at most {max_len} characters")
    return value


def _optional_farm_label(args: dict[str, Any], key: str = "farm") -> str | None:
    if key not in args or args[key] is None:
        return None
    value = args[key]
    if type(value) is int:
        if value < 1:
            raise ValueError(f"'{key}' must be >= 1")
        return str(value)
    if isinstance(value, str):
        cleaned = value.strip()
        if not cleaned or len(cleaned) > MAX_KIND_LEN:
            raise ValueError(f"'{key}' must be a non-empty string up to {MAX_KIND_LEN} characters")
        return cleaned
    raise ValueError(f"'{key}' must be a string or positive integer")


def _optional_timestamp(args: dict[str, Any], key: str) -> float | None:
    if key not in args or args[key] is None:
        return None
    value = args[key]
    if type(value) is bool:
        raise ValueError(f"'{key}' must be a Unix timestamp or ISO 8601 string")
    if isinstance(value, (int, float)):
        ts = float(value)
        if not math.isfinite(ts):
            raise ValueError(f"'{key}' must be a finite number")
        return ts
    if isinstance(value, str):
        cleaned = value.strip()
        if not cleaned or len(cleaned) > MAX_TIME_LEN:
            raise ValueError(f"'{key}' must be a non-empty string up to {MAX_TIME_LEN} characters")
        try:
            ts = float(cleaned)
        except ValueError:
            iso = f"{cleaned[:-1]}+00:00" if cleaned.endswith("Z") else cleaned
            try:
                ts = datetime.fromisoformat(iso).timestamp()
            except ValueError:
                raise ValueError(
                    f"'{key}' must be a Unix timestamp or valid ISO 8601 string"
                ) from None
        if not math.isfinite(ts):
            raise ValueError(f"'{key}' must be a finite timestamp")
        return ts
    raise ValueError(f"'{key}' must be a Unix timestamp or ISO 8601 string")


def _filter_status_for_farm(data: dict[str, Any], farm: int) -> dict[str, Any]:
    farms = data.get("farms") if isinstance(data.get("farms"), list) else []
    details_map = data.get("farm_details") if isinstance(data.get("farm_details"), dict) else {}
    farm_entry = next((item for item in farms if isinstance(item, dict) and item.get("farm") == farm), None)
    details = details_map.get(str(farm))
    if farm_entry is None and details is None:
        raise RestClientError(f"Farm {farm} not found in status response")
    out: dict[str, Any] = {
        "version": data.get("version"),
        "updated": data.get("updated"),
        "farm": farm_entry,
        "details": details,
        "builders": data.get("builders", []),
    }
    for key in ("tactical_onnx", "autotrain"):
        if key in data:
            out[key] = data[key]
    return out


def _env_token() -> str:
    return (os.environ.get(ENV_WEB_TOKEN) or "").strip()


def _call_rest_tool(name: str, args: dict[str, Any], client: RestClient | None) -> dict[str, Any]:
    raw_token = _env_token()
    try:
        active = client if client is not None else RestClient.from_env()
    except (ValueError, RestClientError) as exc:
        return _tool_error(str(exc), token=raw_token)

    try:
        if name == "cocfarm_status":
            _check_allowed_keys(args, {"farm"})
            farm = _optional_int(args, "farm", minimum=1)
            data = active.request("GET", "/api/v1/status")
            if isinstance(data, dict) and data.get("ok") is False:
                return _tool_error(str(data.get("error") or "API reported failure"), token=active._token)
            if farm is not None:
                if not isinstance(data, dict):
                    return _tool_error("Unexpected status payload format", token=active._token)
                data = _filter_status_for_farm(data, farm)
            return _tool_ok(data, token=active._token)

        if name == "cocfarm_list_profiles":
            _check_allowed_keys(args, {"farm"})
            farm = _require_int(args, "farm", default=1, minimum=1)
            data = active.request("GET", "/api/v1/profiles", params={"farm": farm})
        elif name == "cocfarm_recent_logs":
            _check_allowed_keys(args, {"farm", "lines"})
            farm = _require_int(args, "farm", default=1, minimum=1)
            lines = _require_int(args, "lines", default=80, minimum=1, maximum=MAX_LOG_LINES)
            data = active.request("GET", "/api/v1/logs", params={"farm": farm, "lines": lines})
        elif name == "cocfarm_pause_farm":
            _check_allowed_keys(args, {"farm"})
            farm = _require_int(args, "farm", minimum=1)
            data = active.request("POST", f"/api/v1/control/{farm}/pause", body={})
        elif name == "cocfarm_resume_farm":
            _check_allowed_keys(args, {"farm"})
            farm = _require_int(args, "farm", minimum=1)
            data = active.request("POST", f"/api/v1/control/{farm}/resume", body={})
        else:
            return _tool_error(f"Unknown tool: {name}", token=active._token)
    except (ValueError, RestClientError) as exc:
        return _tool_error(str(exc), token=active._token)

    if isinstance(data, dict) and data.get("ok") is False:
        return _tool_error(str(data.get("error") or "API reported failure"), token=active._token)
    return _tool_ok(data, token=active._token)


def _call_recall_history(args: dict[str, Any], history_db: str | Path | None) -> dict[str, Any]:
    token = _env_token()
    try:
        _check_allowed_keys(args, {"query", "farm", "kind", "since", "until", "limit"})
        query = _optional_str(args, "query", max_len=MAX_QUERY_LEN)
        farm = _optional_farm_label(args, "farm")
        kind = _optional_str(args, "kind", max_len=MAX_KIND_LEN)
        since = _optional_timestamp(args, "since")
        until = _optional_timestamp(args, "until")
        limit = _require_int(args, "limit", default=20, minimum=1, maximum=MAX_HISTORY_LIMIT)
    except ValueError as exc:
        return _tool_error(str(exc), token=token)

    raw_db = str(history_db).strip() if history_db is not None else os.environ.get(ENV_HISTORY_DB, "").strip()
    if not raw_db:
        return _tool_error(f"{ENV_HISTORY_DB} is not configured", token=token)
    if "\x00" in raw_db:
        return _tool_error(f"{ENV_HISTORY_DB} contains an invalid path", token=token)
    db_path = Path(raw_db)
    if not db_path.is_file():
        return _tool_error(f"History database not found: {db_path}", token=token)

    try:
        from farmbot.history_store import HistoryStore
    except ImportError as exc:
        return _tool_error(f"HistoryStore is unavailable: {exc}", token=token)

    store = None
    try:
        store = HistoryStore(db_path)
        events = store.recall_history(
            query=query,
            farm=farm,
            kind=kind,
            since=since,
            until=until,
            limit=limit,
        )
    except Exception as exc:
        return _tool_error(f"History recall failed: {exc}", token=token)
    finally:
        if store is not None:
            try:
                store.close()
            except Exception:
                log.debug("Failed closing HistoryStore", exc_info=True)
    return _tool_ok({"ok": True, "count": len(events), "events": events}, token=token)


def _handle_tool_call(
    msg_id: Any,
    params: dict[str, Any],
    *,
    client: RestClient | None,
    history_db: str | Path | None,
) -> dict[str, Any]:
    name = params.get("name")
    if not isinstance(name, str) or not name.strip():
        return _rpc_error(msg_id, ERR_INVALID_PARAMS, "Tool 'name' must be a non-empty string")
    raw_args = params.get("arguments", {})
    if raw_args is None:
        raw_args = {}
    if not isinstance(raw_args, dict):
        return _rpc_error(msg_id, ERR_INVALID_PARAMS, "Tool 'arguments' must be an object")
    if name not in _TOOL_NAMES:
        return _rpc_error(msg_id, ERR_INVALID_PARAMS, f"Unknown tool: {name}")

    if name == "cocfarm_recall_history":
        result = _call_recall_history(raw_args, history_db)
    else:
        result = _call_rest_tool(name, raw_args, client)
    return _rpc_result(msg_id, result)


def handle_message(
    msg: Any,
    *,
    client: RestClient | None = None,
    history_db: str | Path | None = None,
) -> dict[str, Any] | None:
    """Process one parsed JSON-RPC 2.0 MCP message and return a response or ``None``."""
    if not isinstance(msg, dict):
        return _rpc_error(None, ERR_INVALID_REQUEST, "Invalid Request: expected JSON object")

    has_id = "id" in msg
    msg_id = msg.get("id")
    if has_id and (type(msg_id) is bool or not isinstance(msg_id, (str, int, type(None)))):
        return _rpc_error(None, ERR_INVALID_REQUEST, "Invalid Request: bad id")
    if msg.get("jsonrpc") != JSONRPC_VERSION:
        return _rpc_error(msg_id, ERR_INVALID_REQUEST, "Invalid Request: jsonrpc must be '2.0'")
    method = msg.get("method")
    if not isinstance(method, str) or not method.strip():
        return _rpc_error(msg_id, ERR_INVALID_REQUEST, "Invalid Request: method must be a string")

    params = msg.get("params", {})
    if params is None:
        params = {}
    if not isinstance(params, dict):
        return None if not has_id else _rpc_error(msg_id, ERR_INVALID_PARAMS, "params must be an object")

    # Notifications (no id) never produce a response frame.
    if method == "notifications/initialized" or not has_id:
        return None

    try:
        if method == "initialize":
            return _rpc_result(
                msg_id,
                {
                    "protocolVersion": PROTOCOL_VERSION,
                    "capabilities": {"tools": {}},
                    "serverInfo": SERVER_INFO,
                },
            )
        if method == "ping":
            return _rpc_result(msg_id, {})
        if method == "tools/list":
            return _rpc_result(msg_id, {"tools": TOOLS})
        if method == "tools/call":
            return _handle_tool_call(msg_id, params, client=client, history_db=history_db)
        return _rpc_error(msg_id, ERR_METHOD_NOT_FOUND, f"Method not found: {method}")
    except Exception:
        log.exception("Unhandled error in MCP method %s", method)
        return _rpc_error(msg_id, ERR_INTERNAL, "Internal server error")


class McpServer:
    """Stateful wrapper binding a ``RestClient`` and optional history DB path."""

    def __init__(
        self,
        client: RestClient | None = None,
        history_db: str | Path | None = None,
    ) -> None:
        self.client = client
        self.history_db = history_db

    def handle_message(self, msg: Any) -> dict[str, Any] | None:
        return handle_message(msg, client=self.client, history_db=self.history_db)


def serve_stdio(
    stdin: TextIO | None = None,
    stdout: TextIO | None = None,
    *,
    client: RestClient | None = None,
    history_db: str | Path | None = None,
) -> None:
    """Run the line-delimited JSON-RPC 2.0 MCP loop over ``stdin``/``stdout``."""
    in_stream = sys.stdin if stdin is None else stdin
    out_stream = sys.stdout if stdout is None else stdout

    while True:
        line = in_stream.readline(MAX_STDIO_LINE_BYTES + 1)
        if not line:
            break
        if len(line) > MAX_STDIO_LINE_BYTES:
            # Drain the remainder of the oversized line so the next read aligns cleanly.
            while line and not line.endswith("\n"):
                line = in_stream.readline(MAX_STDIO_LINE_BYTES + 1)
            resp: dict[str, Any] | None = _rpc_error(
                None, ERR_INVALID_REQUEST, "Request line exceeded maximum size"
            )
        else:
            stripped = line.strip()
            if not stripped:
                continue
            try:
                msg = json.loads(stripped)
            except ValueError:
                resp = _rpc_error(None, ERR_PARSE, "Parse error: invalid JSON")
            else:
                resp = handle_message(msg, client=client, history_db=history_db)
        if resp is not None:
            out_stream.write(json.dumps(resp, ensure_ascii=False) + "\n")
            out_stream.flush()


def main() -> None:
    """CLI entry point for launching COCFARM's MCP server over stdio."""
    logging.basicConfig(level=logging.INFO, stream=sys.stderr, format="%(levelname)s %(name)s: %(message)s")
    if hasattr(sys.stdin, "reconfigure"):
        sys.stdin.reconfigure(encoding="utf-8", errors="replace")
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    serve_stdio()


if __name__ == "__main__":
    main()
