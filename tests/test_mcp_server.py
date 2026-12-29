"""Mocked unit tests for farmbot.mcp_server (zero network or ADB calls)."""

from __future__ import annotations

import io
import json
import sys
import types
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

import pytest

from farmbot import mcp_server
from farmbot.mcp_server import (
    DEFAULT_WEB_URL,
    ERR_INVALID_PARAMS,
    ERR_INVALID_REQUEST,
    ERR_METHOD_NOT_FOUND,
    ERR_PARSE,
    PROTOCOL_VERSION,
    McpServer,
    RestClient,
    RestClientError,
    handle_message,
    is_loopback_host,
    serve_stdio,
    validate_base_url,
)


class FakeResponse:
    def __init__(self, payload: Any, *, raw: bytes | None = None) -> None:
        self._raw = raw if raw is not None else json.dumps(payload).encode("utf-8")

    def read(self, size: int = -1) -> bytes:
        return self._raw if size < 0 else self._raw[:size]

    def __enter__(self) -> FakeResponse:
        return self

    def __exit__(self, *exc: object) -> None:
        return None


class RecordingOpener:
    def __init__(self, responses: dict[tuple[str, str], Any] | None = None, *, error: Exception | None = None) -> None:
        self.calls: list[urllib.request.Request] = []
        self.responses = responses or {}
        self.error = error

    def __call__(self, req: urllib.request.Request, timeout: float = 10.0) -> FakeResponse:
        self.calls.append(req)
        if self.error is not None:
            raise self.error
        key = (req.get_method(), req.full_url)
        if key not in self.responses:
            raise AssertionError(f"Unexpected HTTP call: {key}")
        val = self.responses[key]
        if isinstance(val, Exception):
            raise val
        return val if isinstance(val, FakeResponse) else FakeResponse(val)


def _rpc(method: str, params: dict[str, Any] | None = None, msg_id: Any = 1) -> dict[str, Any]:
    msg: dict[str, Any] = {"jsonrpc": "2.0", "id": msg_id, "method": method}
    if params is not None:
        msg["params"] = params
    return msg


def _make_client(responses: dict[tuple[str, str], Any], token: str = "super-secret-tok-123") -> tuple[RestClient, RecordingOpener]:
    opener = RecordingOpener(responses)
    client = RestClient(DEFAULT_WEB_URL, token=token, opener=opener)
    return client, opener


def test_loopback_validation_and_remote_opt_in() -> None:
    assert is_loopback_host("127.0.0.1")
    assert is_loopback_host("127.0.0.9")
    assert is_loopback_host("localhost")
    assert is_loopback_host("::1")
    assert not is_loopback_host("192.168.1.50")
    assert not is_loopback_host("example.com")
    assert not is_loopback_host("127.0.0.1.evil.com")
    assert not is_loopback_host("")

    url, loopback = validate_base_url("http://127.0.0.1:8765/")
    assert url == "http://127.0.0.1:8765"
    assert loopback is True

    with pytest.raises(ValueError, match="COCFARM_MCP_ALLOW_REMOTE=1"):
        validate_base_url("http://192.168.1.20:8080")
    with pytest.raises(ValueError, match="COCFARM_MCP_ALLOW_REMOTE=1"):
        RestClient("https://farm.example.com:8080", token="tok")

    remote_url, remote_loopback = validate_base_url("https://farm.example.com:8443/", allow_remote=True)
    assert remote_url == "https://farm.example.com:8443"
    assert remote_loopback is False

    for bad in (
        "",
        "ftp://127.0.0.1:8080",
        "http://user:pass@127.0.0.1:8080",
        "http://127.0.0.1:8080?token=abc",
        "http://127.0.0.1:8080#frag",
        "http://127.0.0.1:99999",
    ):
        with pytest.raises(ValueError):
            validate_base_url(bad, allow_remote=True)


def test_rest_client_from_env_and_repr_hides_token(monkeypatch: pytest.MonkeyPatch) -> None:
    secret = "env-secret-token-xyz"
    monkeypatch.setenv("COCFARM_WEB_URL", "http://127.0.0.1:8765")
    monkeypatch.setenv("COCFARM_WEB_TOKEN", secret)
    monkeypatch.delenv("COCFARM_MCP_ALLOW_REMOTE", raising=False)
    client = RestClient.from_env()
    assert client.base_url == "http://127.0.0.1:8765"
    assert client.has_token is True
    assert secret not in repr(client)

    monkeypatch.setenv("COCFARM_WEB_URL", "http://10.0.0.5:8765")
    with pytest.raises(ValueError, match="COCFARM_MCP_ALLOW_REMOTE=1"):
        RestClient.from_env()
    monkeypatch.setenv("COCFARM_MCP_ALLOW_REMOTE", "1")
    remote = RestClient.from_env()
    assert remote.is_loopback is False


def test_initialize_notifications_ping_and_tools_list() -> None:
    init_resp = handle_message(_rpc("initialize", {"protocolVersion": PROTOCOL_VERSION}, msg_id=10))
    assert init_resp == {
        "jsonrpc": "2.0",
        "id": 10,
        "result": {
            "protocolVersion": PROTOCOL_VERSION,
            "capabilities": {"tools": {}},
            "serverInfo": {"name": "cocfarm-mcp", "version": mcp_server.__version__},
        },
    }
    assert handle_message({"jsonrpc": "2.0", "method": "notifications/initialized"}) is None
    assert handle_message({"jsonrpc": "2.0", "method": "notifications/cancelled", "params": {}}) is None
    assert handle_message(_rpc("ping", msg_id="p1")) == {"jsonrpc": "2.0", "id": "p1", "result": {}}

    listed = handle_message(_rpc("tools/list", msg_id=2))
    assert listed is not None
    names = [t["name"] for t in listed["result"]["tools"]]
    assert names == [
        "cocfarm_status",
        "cocfarm_list_profiles",
        "cocfarm_recent_logs",
        "cocfarm_pause_farm",
        "cocfarm_resume_farm",
        "cocfarm_recall_history",
    ]


def test_status_profiles_logs_pause_resume_send_api_key() -> None:
    secret = "my-secret-api-key-987"
    status_payload = {
        "version": "1.14.0",
        "updated": "12:00:00",
        "farms": [
            {"farm": 1, "account": "Alpha", "state": "running"},
            {"farm": 2, "account": "Beta", "state": "paused"},
        ],
        "farm_details": {
            "1": {"running": True, "paused": False, "town_hall": 14},
            "2": {"running": True, "paused": True, "town_hall": 12},
        },
        "builders": [["Farm 1 — 4 / 5 busy", []]],
    }
    client, opener = _make_client(
        {
            ("GET", f"{DEFAULT_WEB_URL}/api/v1/status"): status_payload,
            ("GET", f"{DEFAULT_WEB_URL}/api/v1/profiles?farm=2"): {
                "ok": True,
                "farm": 2,
                "active": "Beta",
                "profiles": ["Alpha", "Beta"],
            },
            ("GET", f"{DEFAULT_WEB_URL}/api/v1/logs?farm=1&lines=25"): {
                "ok": True,
                "scope": "global",
                "lines": ["line1", "line2"],
            },
            ("POST", f"{DEFAULT_WEB_URL}/api/v1/control/2/pause"): {
                "ok": True,
                "farm": 2,
                "action": "pause",
                "message": "Farm 2 pausing",
            },
            ("POST", f"{DEFAULT_WEB_URL}/api/v1/control/2/resume"): {
                "ok": True,
                "farm": 2,
                "action": "resume",
                "message": "Farm 2 resumed",
            },
        },
        token=secret,
    )
    server = McpServer(client=client)

    r_status = server.handle_message(_rpc("tools/call", {"name": "cocfarm_status", "arguments": {"farm": 2}}))
    assert r_status is not None and r_status["result"]["isError"] is False
    parsed_status = json.loads(r_status["result"]["content"][0]["text"])
    assert parsed_status["farm"]["account"] == "Beta"
    assert parsed_status["details"]["paused"] is True

    r_profiles = server.handle_message(_rpc("tools/call", {"name": "cocfarm_list_profiles", "arguments": {"farm": 2}}))
    assert r_profiles is not None and r_profiles["result"]["isError"] is False
    assert json.loads(r_profiles["result"]["content"][0]["text"])["profiles"] == ["Alpha", "Beta"]

    r_logs = server.handle_message(
        _rpc("tools/call", {"name": "cocfarm_recent_logs", "arguments": {"farm": 1, "lines": 25}})
    )
    assert r_logs is not None and r_logs["result"]["isError"] is False
    assert json.loads(r_logs["result"]["content"][0]["text"])["lines"] == ["line1", "line2"]

    r_pause = server.handle_message(_rpc("tools/call", {"name": "cocfarm_pause_farm", "arguments": {"farm": 2}}))
    assert r_pause is not None and r_pause["result"]["isError"] is False
    assert json.loads(r_pause["result"]["content"][0]["text"])["action"] == "pause"

    r_resume = server.handle_message(_rpc("tools/call", {"name": "cocfarm_resume_farm", "arguments": {"farm": 2}}))
    assert r_resume is not None and r_resume["result"]["isError"] is False
    assert json.loads(r_resume["result"]["content"][0]["text"])["action"] == "resume"

    assert len(opener.calls) == 5
    for req in opener.calls:
        assert req.get_header("X-api-key") == secret
    # Missing farm returns clean isError.
    r_missing = server.handle_message(_rpc("tools/call", {"name": "cocfarm_status", "arguments": {"farm": 99}}))
    assert r_missing is not None and r_missing["result"]["isError"] is True
    assert "99" in r_missing["result"]["content"][0]["text"]


def test_http_error_and_ok_false_redact_token() -> None:
    secret = "leak-check-token-42"
    err_body = json.dumps({"ok": False, "error": f"Bad key {secret}"}).encode("utf-8")
    http_err = urllib.error.HTTPError(
        f"{DEFAULT_WEB_URL}/api/v1/status",
        403,
        "Forbidden",
        hdrs=None,  # type: ignore[arg-type]
        fp=io.BytesIO(err_body),
    )
    client, _ = _make_client({("GET", f"{DEFAULT_WEB_URL}/api/v1/status"): http_err}, token=secret)
    resp = handle_message(_rpc("tools/call", {"name": "cocfarm_status", "arguments": {}}), client=client)
    assert resp is not None
    assert resp["result"]["isError"] is True
    text = resp["result"]["content"][0]["text"]
    assert "HTTP 403" in text
    assert secret not in text
    assert "[REDACTED]" in text

    # Redirect refusal prevents forwarding X-API-Key.
    handler = mcp_server._NoRedirectHandler()
    with pytest.raises(RestClientError, match="redirect"):
        handler.redirect_request(None, None, 302, "Found", {}, "https://evil.example/")

    # HTTP 200 with ok=False is surfaced as isError=True.
    ok_false_client, _ = _make_client(
        {("POST", f"{DEFAULT_WEB_URL}/api/v1/control/1/pause"): {"ok": False, "error": f"denied {secret}"}},
        token=secret,
    )
    resp2 = handle_message(_rpc("tools/call", {"name": "cocfarm_pause_farm", "arguments": {"farm": 1}}), client=ok_false_client)
    assert resp2 is not None and resp2["result"]["isError"] is True
    assert secret not in resp2["result"]["content"][0]["text"]
    assert "[REDACTED]" in resp2["result"]["content"][0]["text"]


def test_recall_history_missing_and_mocked_store(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("COCFARM_HISTORY_DB", raising=False)
    r_unconfigured = handle_message(_rpc("tools/call", {"name": "cocfarm_recall_history", "arguments": {}}))
    assert r_unconfigured is not None and r_unconfigured["result"]["isError"] is True
    assert "COCFARM_HISTORY_DB" in r_unconfigured["result"]["content"][0]["text"]

    missing_db = tmp_path / "missing.db"
    r_missing = handle_message(
        _rpc("tools/call", {"name": "cocfarm_recall_history", "arguments": {}}),
        history_db=missing_db,
    )
    assert r_missing is not None and r_missing["result"]["isError"] is True
    assert "not found" in r_missing["result"]["content"][0]["text"]

    db_file = tmp_path / "history.db"
    db_file.write_bytes(b"")
    recorded: dict[str, Any] = {}

    class FakeHistoryStore:
        def __init__(self, path: Path) -> None:
            recorded["path"] = path
            recorded["closed"] = False

        def recall_history(self, **kwargs: Any) -> list[dict[str, Any]]:
            recorded["kwargs"] = kwargs
            return [{"id": 1, "kind": "attack", "message": "won 500k gold"}]

        def close(self) -> None:
            recorded["closed"] = True

    fake_mod = types.ModuleType("farmbot.history_store")
    fake_mod.HistoryStore = FakeHistoryStore  # type: ignore[attr-defined]
    monkeypatch.setitem(sys.modules, "farmbot.history_store", fake_mod)

    resp = handle_message(
        _rpc(
            "tools/call",
            {
                "name": "cocfarm_recall_history",
                "arguments": {"query": "gold", "farm": 2, "kind": "attack", "since": "2026-12-01", "limit": 5},
            },
        ),
        history_db=db_file,
    )
    assert resp is not None and resp["result"]["isError"] is False
    payload = json.loads(resp["result"]["content"][0]["text"])
    assert payload == {"ok": True, "count": 1, "events": [{"id": 1, "kind": "attack", "message": "won 500k gold"}]}
    assert recorded["path"] == db_file
    assert recorded["closed"] is True
    assert recorded["kwargs"]["query"] == "gold"
    assert recorded["kwargs"]["farm"] == "2"
    assert recorded["kwargs"]["kind"] == "attack"
    assert isinstance(recorded["kwargs"]["since"], float)
    assert recorded["kwargs"]["until"] is None
    assert recorded["kwargs"]["limit"] == 5


def test_recall_history_real_history_store_round_trip(tmp_path: Path) -> None:
    from farmbot.history_store import HistoryStore

    db_file = tmp_path / "real_history.db"
    with HistoryStore(db_file) as store:
        store.record_event("attack", "looted 750k gold", farm="2", account="Beta", ts=1700000100.0)
        store.record_event("upgrade", "started hero", farm="1", account="Alpha", ts=1700000200.0)

    resp = handle_message(
        _rpc(
            "tools/call",
            {
                "name": "cocfarm_recall_history",
                "arguments": {"query": "750k", "farm": 2, "since": 1700000000, "until": 1700000150, "limit": 10},
            },
        ),
        history_db=db_file,
    )
    assert resp is not None and resp["result"]["isError"] is False
    payload = json.loads(resp["result"]["content"][0]["text"])
    assert payload["ok"] is True
    assert payload["count"] == 1
    assert payload["events"][0]["message"] == "looted 750k gold"

    # Bad timestamps / non-finite numbers fail cleanly.
    for bad_args in (
        {"since": "not-a-date"},
        {"since": float("nan")},
        {"until": True},
        {"farm": 0},
        {"farm": ""},
    ):
        bad_resp = handle_message(
            _rpc("tools/call", {"name": "cocfarm_recall_history", "arguments": bad_args}),
            history_db=db_file,
        )
        assert bad_resp is not None and bad_resp["result"]["isError"] is True


def test_invalid_jsonrpc_tools_and_arguments(monkeypatch: pytest.MonkeyPatch) -> None:
    assert handle_message("not-an-object")["error"]["code"] == ERR_INVALID_REQUEST  # type: ignore[index]
    assert handle_message({"jsonrpc": "1.0", "id": 1, "method": "ping"})["error"]["code"] == ERR_INVALID_REQUEST  # type: ignore[index]
    assert handle_message({"jsonrpc": "2.0", "id": True, "method": "ping"})["error"]["code"] == ERR_INVALID_REQUEST  # type: ignore[index]
    assert handle_message(_rpc("does/not/exist"))["error"]["code"] == ERR_METHOD_NOT_FOUND  # type: ignore[index]
    assert handle_message(_rpc("tools/call", {"name": "no_such_tool"}))["error"]["code"] == ERR_INVALID_PARAMS  # type: ignore[index]
    assert handle_message(_rpc("tools/call", {"name": "cocfarm_status", "arguments": "bad"}))["error"]["code"] == ERR_INVALID_PARAMS  # type: ignore[index]

    client, _ = _make_client({})
    bad_calls = [
        ("cocfarm_recent_logs", {"lines": 9999}),
        ("cocfarm_recent_logs", {"lines": 0}),
        ("cocfarm_recent_logs", {"lines": True}),
        ("cocfarm_list_profiles", {"farm": 0}),
        ("cocfarm_pause_farm", {}),
        ("cocfarm_resume_farm", {"farm": "1"}),
        ("cocfarm_status", {"unexpected": 1}),
        ("cocfarm_recall_history", {"limit": 500}),
    ]
    for tool_name, args in bad_calls:
        resp = handle_message(_rpc("tools/call", {"name": tool_name, "arguments": args}), client=client)
        assert resp is not None
        assert resp["result"]["isError"] is True, f"Expected isError for {tool_name}({args})"

    # Non-loopback env var surfaces cleanly as isError without leaking token.
    secret = "never-leak-me"
    monkeypatch.setenv("COCFARM_WEB_URL", "http://evil.example.com:8080")
    monkeypatch.setenv("COCFARM_WEB_TOKEN", secret)
    monkeypatch.delenv("COCFARM_MCP_ALLOW_REMOTE", raising=False)
    resp = handle_message(_rpc("tools/call", {"name": "cocfarm_status", "arguments": {}}))
    assert resp is not None and resp["result"]["isError"] is True
    assert "COCFARM_MCP_ALLOW_REMOTE=1" in resp["result"]["content"][0]["text"]
    assert secret not in resp["result"]["content"][0]["text"]


def test_serve_stdio_round_trip_over_stringio() -> None:
    client, _ = _make_client({("GET", f"{DEFAULT_WEB_URL}/api/v1/status"): {"version": "1.14.0", "farms": []}})
    stdin = io.StringIO(
        "\n".join(
            [
                "",
                json.dumps(_rpc("initialize", {"protocolVersion": PROTOCOL_VERSION}, msg_id=1)),
                json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}),
                "{broken json",
                json.dumps(_rpc("ping", msg_id=2)),
                json.dumps(_rpc("tools/call", {"name": "cocfarm_status", "arguments": {}}, msg_id=3)),
            ]
        )
        + "\n"
    )
    stdout = io.StringIO()
    serve_stdio(stdin, stdout, client=client)

    lines = [json.loads(line) for line in stdout.getvalue().splitlines()]
    assert len(lines) == 4
    assert lines[0]["id"] == 1 and lines[0]["result"]["serverInfo"]["name"] == "cocfarm-mcp"
    assert lines[1]["error"]["code"] == ERR_PARSE
    assert lines[2] == {"jsonrpc": "2.0", "id": 2, "result": {}}
    assert lines[3]["id"] == 3 and lines[3]["result"]["isError"] is False
    assert json.loads(lines[3]["result"]["content"][0]["text"]) == {"version": "1.14.0", "farms": []}


def test_oversized_stdio_line_rejected(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(mcp_server, "MAX_STDIO_LINE_BYTES", 64)
    stdin = io.StringIO("x" * 100 + "\n" + json.dumps(_rpc("ping", msg_id=9)) + "\n")
    stdout = io.StringIO()
    serve_stdio(stdin, stdout)
    lines = [json.loads(line) for line in stdout.getvalue().splitlines()]
    assert len(lines) == 2
    assert lines[0]["error"]["code"] == ERR_INVALID_REQUEST
    assert lines[1] == {"jsonrpc": "2.0", "id": 9, "result": {}}
