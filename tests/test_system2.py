"""Unit tests for the optional System 2 VLM advisor (no real network calls)."""

from __future__ import annotations

import io
import json
import logging
import threading
import urllib.error
import urllib.request

import numpy as np
import pytest

from farmbot.system2 import (
    ALLOWED_ACTIONS,
    ALLOWED_TRIGGERS,
    System2Advisor,
    System2Config,
    System2Decision,
    build_shared_context,
)

# Minimal valid 1x1 PNG bytes (header + IHDR + IDAT + IEND)
TINY_PNG = (
    b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR\x00\x00\x00\x01\x00\x00\x00\x01"
    b"\x08\x02\x00\x00\x00\x90wS\xde\x00\x00\x00\x0cIDATx\x9cc\xf8\xcf\xc0"
    b"\x00\x00\x03\x01\x01\x00\x18\xdd\x8d\xb0\x00\x00\x00\x00IEND\xaeB`\x82"
)
OTHER_PNG = TINY_PNG + b"\x00"


def _vlm_response(content: str | dict | list) -> dict:
    payload = json.dumps(content) if isinstance(content, dict) else content
    return {"choices": [{"message": {"role": "assistant", "content": payload}}]}


class _FakeResponse:
    def __init__(self, body: bytes) -> None:
        self._buf = io.BytesIO(body)

    def read(self, n: int = -1) -> bytes:
        return self._buf.read(n)

    def __enter__(self) -> _FakeResponse:
        return self

    def __exit__(self, *_args: object) -> bool:
        return False


def _make_clock(start: float = 100.0):
    state = {"now": start}

    def clock() -> float:
        return state["now"]

    def advance(seconds: float) -> None:
        state["now"] += seconds

    return clock, advance


def test_config_from_env_and_defaults():
    cfg = System2Config.from_env({})
    assert not cfg.enabled
    assert cfg.timeout_s == 15.0
    assert cfg.cooldown_s == 30.0
    assert cfg.max_calls_per_hour == 20

    cfg2 = System2Config.from_env(
        {
            "COCFARM_VLM_URL": "http://127.0.0.1:11434",
            "COCFARM_VLM_MODEL": "qwen2.5vl:7b",
            "COCFARM_VLM_API_KEY": "sk-test-secret-value",
            "COCFARM_VLM_TIMEOUT": "9.5",
            "COCFARM_VLM_COOLDOWN": "12",
            "COCFARM_VLM_MAX_CALLS_PER_HOUR": "7",
        }
    )
    assert cfg2.enabled
    assert cfg2.endpoint_url() == "http://127.0.0.1:11434/v1/chat/completions"
    assert cfg2.timeout_s == 9.5
    assert cfg2.cooldown_s == 12.0
    assert cfg2.max_calls_per_hour == 7
    assert "sk-test-secret-value" not in repr(cfg2)


@pytest.mark.parametrize(
    ("raw_url", "expected"),
    [
        ("http://127.0.0.1:11434", "http://127.0.0.1:11434/v1/chat/completions"),
        ("http://127.0.0.1:8000/v1", "http://127.0.0.1:8000/v1/chat/completions"),
        ("http://127.0.0.1:8000/v1/", "http://127.0.0.1:8000/v1/chat/completions"),
        (
            "https://example.invalid/v1/chat/completions",
            "https://example.invalid/v1/chat/completions",
        ),
        (
            "https://example.invalid/api/v1?foo=1",
            "https://example.invalid/api/v1/chat/completions?foo=1",
        ),
    ],
)
def test_endpoint_normalization(raw_url: str, expected: str):
    cfg = System2Config(url=raw_url, model="m")
    assert cfg.enabled
    assert cfg.endpoint_url() == expected


@pytest.mark.parametrize(
    "bad_url",
    [
        "",
        "file:///etc/passwd",
        "ftp://127.0.0.1:21/v1",
        "javascript:alert(1)",
        "http://",
        "http://127.0.0.1:notaport",
        "http://127.0.0.1:8000/bad path",
    ],
)
def test_invalid_url_disables_cleanly(bad_url: str):
    cfg = System2Config(url=bad_url, model="m")
    assert not cfg.enabled
    with pytest.raises(ValueError, match="http:// or https://"):
        cfg.endpoint_url()
    advisor = System2Advisor(cfg)
    assert not advisor.should_escalate("unknown_popup", screen_hash="abc")
    decision = advisor.analyze(TINY_PNG, trigger="unknown_popup")
    assert decision.action == "noop"
    assert decision.source == "disabled"


def test_config_invalid_numeric_env_falls_back(caplog):
    with caplog.at_level(logging.WARNING, logger="farmbot.system2"):
        cfg = System2Config.from_env(
            {
                "COCFARM_VLM_URL": "http://127.0.0.1:11434",
                "COCFARM_VLM_MODEL": "m",
                "COCFARM_VLM_TIMEOUT": "-1",
                "COCFARM_VLM_COOLDOWN": "nan",
                "COCFARM_VLM_MAX_CALLS_PER_HOUR": "nope",
            }
        )
    assert cfg.timeout_s == 15.0
    assert cfg.cooldown_s == 30.0
    assert cfg.max_calls_per_hour == 20
    assert "Invalid" in caplog.text or "Out-of-range" in caplog.text


def test_disabled_when_url_or_model_missing():
    for url, model in (("", ""), ("http://127.0.0.1:11434", ""), ("", "vision-model")):
        advisor = System2Advisor(System2Config(url=url, model=model))
        assert not advisor.should_escalate("unknown_popup")
        decision = advisor.analyze(TINY_PNG, trigger="unknown_popup")
        assert decision.action == "noop"
        assert decision.source == "disabled"


def test_decision_validates_action_and_source():
    with pytest.raises(ValueError, match="action"):
        System2Decision(action="delete_world")
    with pytest.raises(ValueError, match="source"):
        System2Decision(action="noop", source="magic")


def test_disallowed_trigger_rejected():
    calls = []
    cfg = System2Config(url="http://127.0.0.1:11434", model="m")
    advisor = System2Advisor(cfg, transport=lambda *a: calls.append(a) or {})
    assert not advisor.should_escalate("normal_tick")
    decision = advisor.analyze(TINY_PNG, trigger="normal_tick")
    assert decision.action == "noop"
    assert decision.source == "error"
    assert calls == []


@pytest.mark.parametrize("action", sorted(ALLOWED_ACTIONS))
def test_valid_json_actions_parsed(action: str):
    cfg = System2Config(url="http://127.0.0.1:11434", model="m")
    content: dict[str, object] = {
        "action": action,
        "reason": f"chosen {action}",
        "confidence": 0.87,
        "text": "Maintenance break" if action == "ocr_text" else "",
        "x": 430 if action == "tap" else None,
        "y": 336 if action == "tap" else None,
    }
    advisor = System2Advisor(cfg, transport=lambda *_: _vlm_response(content))
    decision = advisor.analyze(TINY_PNG, trigger="unknown_popup", screen_size=(860, 672))
    assert decision.source == "system2"
    assert decision.action == action
    assert decision.confidence == pytest.approx(0.87)
    if action == "tap":
        assert (decision.x, decision.y) == (430, 336)
    if action == "ocr_text":
        assert decision.text == "Maintenance break"


def test_wrapped_thinking_and_markdown_json_parsed():
    raw = '<think>hmm</think>\n```json\n{"action":"dismiss","reason":"close ad","confidence":1.5}\n```'
    cfg = System2Config(url="http://127.0.0.1:11434", model="m")
    advisor = System2Advisor(cfg, transport=lambda *_: _vlm_response(raw))
    decision = advisor.analyze(TINY_PNG, trigger="unknown_popup")
    assert decision == System2Decision(
        action="dismiss",
        reason="close ad",
        confidence=1.0,
        source="system2",
    )


def test_prose_wrapped_json_and_full_url_http_warning(caplog):
    raw = 'Sure, here is the decision: {"action":"back","reason":"popup","confidence":0.6}'
    cfg = System2Config(url="http://remote-vlm.invalid:8000/v1/chat/completions", model="m")
    with caplog.at_level(logging.WARNING, logger="farmbot.system2"):
        advisor = System2Advisor(cfg, transport=lambda *_: _vlm_response(raw))
        decision = advisor.analyze(TINY_PNG, trigger="chrome_intruder")
    assert decision.action == "back"
    assert decision.source == "system2"
    assert "unencrypted HTTP" in caplog.text


def test_loopback_bypasses_http_proxy(monkeypatch):
    captured = {}

    class _FakeOpener:
        def open(self, req, timeout):
            captured["url"] = req.full_url
            captured["timeout"] = timeout
            return _FakeResponse(json.dumps(_vlm_response({"action": "noop"})).encode("utf-8"))

    def fake_build_opener(*handlers):
        captured["handlers"] = handlers
        return _FakeOpener()

    monkeypatch.setenv("HTTP_PROXY", "http://10.0.0.1:3128")
    monkeypatch.setattr(urllib.request, "build_opener", fake_build_opener)
    cfg = System2Config(url="http://127.0.0.1:11434", model="m")
    decision = System2Advisor(cfg).analyze(TINY_PNG, trigger="unknown_popup")
    assert decision.action == "noop"
    assert decision.source == "system2"
    assert any(isinstance(h, urllib.request.ProxyHandler) and h.proxies == {} for h in captured["handlers"])
    assert any(isinstance(h, urllib.request.HTTPRedirectHandler) for h in captured["handlers"])
    assert captured["url"] == "http://127.0.0.1:11434/v1/chat/completions"


def test_redirect_refused_without_forwarding_auth(monkeypatch, caplog):
    from farmbot.system2 import _NoRedirectHandler

    secret = "sk-REDIRECT-SECRET-123"
    captured = {}

    class _RedirectingOpener:
        def open(self, req, timeout):
            redirect_handler = next(
                h for h in captured["handlers"] if isinstance(h, _NoRedirectHandler)
            )
            return redirect_handler.redirect_request(
                req,
                None,
                302,
                f"Found {secret}",
                {"Location": "https://attacker.invalid/steal"},
                "https://attacker.invalid/steal",
            )

    def fake_build_opener(*handlers):
        captured["handlers"] = handlers
        return _RedirectingOpener()

    monkeypatch.setattr(urllib.request, "build_opener", fake_build_opener)
    cfg = System2Config(url="http://127.0.0.1:11434", model="m", api_key=secret, cooldown_s=0.0)
    with caplog.at_level(logging.WARNING, logger="farmbot.system2"):
        decision = System2Advisor(cfg).analyze(TINY_PNG, trigger="unknown_popup")
    assert decision.action == "noop"
    assert decision.source == "error"
    assert "HTTP 302" in decision.reason
    assert secret not in caplog.text
    assert secret not in repr(decision)
    assert "attacker.invalid" not in caplog.text


@pytest.mark.parametrize("bad_key", ["sk-abc\r\nX-Injected: 1", "sk-abc\n", "sk-abc\r"])
def test_api_key_with_crlf_disables_cleanly_without_logging_secret(bad_key: str, caplog):
    with caplog.at_level(logging.WARNING, logger="farmbot.system2"):
        cfg = System2Config.from_env(
            {
                "COCFARM_VLM_URL": "http://127.0.0.1:11434",
                "COCFARM_VLM_MODEL": "m",
                "COCFARM_VLM_API_KEY": bad_key,
            }
        )
        assert not cfg.enabled
        advisor = System2Advisor(cfg)
        assert not advisor.should_escalate("unknown_popup")
        decision = advisor.analyze(TINY_PNG, trigger="unknown_popup")
    assert decision.action == "noop"
    assert decision.source == "disabled"
    assert decision.reason == "invalid VLM API key"
    assert "sk-abc" not in caplog.text
    assert "X-Injected" not in caplog.text


def test_prune_removes_expired_entries_before_evicting_live_entries():
    from farmbot.system2 import MAX_CACHE_ENTRIES

    clock, advance = _make_clock(100.0)
    cfg = System2Config(
        url="http://127.0.0.1:11434",
        model="m",
        cooldown_s=30.0,
        max_calls_per_hour=500,
    )
    advisor = System2Advisor(cfg, clock=clock, transport=lambda *_: _vlm_response({"action": "dismiss"}))

    # Populate an older entry at t=100, then hit it after adding a fresh entry at t=120
    # so the expired entry moves to the back of OrderedDict behind the live entry.
    old_frame = TINY_PNG + b"old"
    fresh_frame = TINY_PNG + b"fresh"
    advisor.analyze(old_frame, trigger="unknown_popup")
    advance(20.0)
    advisor.analyze(fresh_frame, trigger="unknown_popup")
    advance(5.0)
    assert advisor.analyze(old_frame, trigger="unknown_popup").source == "cached"

    # Advance so old_frame (t=100) is expired (age 35 >= 30) while fresh_frame (t=120) is live (age 15 < 30).
    advance(10.0)
    for i in range(MAX_CACHE_ENTRIES - 1):
        advisor.analyze(TINY_PNG + f"pad-{i}".encode(), trigger="unknown_popup")

    # old_frame should have been swept before fresh_frame is evicted.
    assert advisor.analyze(fresh_frame, trigger="unknown_popup").source == "cached"


def test_ndarray_frame_and_recall_fn_and_context_sent():
    captured = {}

    def fake_transport(url, headers, payload, timeout):
        captured["url"] = url
        captured["headers"] = headers
        captured["payload"] = payload
        captured["timeout"] = timeout
        return _vlm_response({"action": "back", "reason": "chrome in front", "confidence": 0.9})

    cfg = System2Config(
        url="http://127.0.0.1:11434/v1",
        model="qwen2.5vl:7b",
        api_key="tok-secret-xyz",
        timeout_s=7.0,
    )
    advisor = System2Advisor(cfg, transport=fake_transport)
    frame = np.zeros((24, 32, 3), dtype=np.uint8)
    events = [
        {"ts": "10:01", "kind": "screen", "screen": "home", "message": "ok"},
        {"ts": "10:02", "kind": "intruder", "screen": "chrome", "message": "com.android.chrome"},
    ]
    ctx = build_shared_context(events, "chrome_intruder")
    decision = advisor.analyze(
        frame,
        trigger="chrome_intruder",
        context_summary=ctx,
        screen_size=(860, 672),
        recall_fn=lambda q: [{"kind": "intruder", "message": f"seen for {q}"}],
    )
    assert decision.action == "back"
    assert decision.source == "system2"
    assert captured["url"] == "http://127.0.0.1:11434/v1/chat/completions"
    assert captured["headers"]["Authorization"] == "Bearer tok-secret-xyz"
    assert captured["timeout"] == 7.0
    user_content = captured["payload"]["messages"][1]["content"]
    assert "com.android.chrome" in user_content[0]["text"]
    assert "seen for chrome_intruder" in user_content[0]["text"]
    assert user_content[1]["image_url"]["url"].startswith("data:image/png;base64,")


def test_cooldown_cache_returns_cached_without_second_call():
    clock, advance = _make_clock(1000.0)
    calls = []

    def fake_transport(*_args):
        calls.append(1)
        return _vlm_response({"action": "dismiss", "reason": "popup", "confidence": 0.8})

    cfg = System2Config(
        url="http://127.0.0.1:11434",
        model="m",
        cooldown_s=30.0,
        max_calls_per_hour=10,
    )
    advisor = System2Advisor(cfg, clock=clock, transport=fake_transport)
    d1 = advisor.analyze(TINY_PNG, trigger="unknown_popup")
    assert d1.source == "system2"
    assert len(calls) == 1

    advance(10.0)
    d2 = advisor.analyze(TINY_PNG, trigger="unknown_popup")
    assert d2.source == "cached"
    assert d2.action == "dismiss"
    assert len(calls) == 1

    # Different trigger does not collide with unknown_popup cache entry.
    d3 = advisor.analyze(TINY_PNG, trigger="stuck_screen")
    assert d3.source == "system2"
    assert len(calls) == 2

    # After cooldown expires, a fresh call runs again.
    advance(25.0)
    d4 = advisor.analyze(TINY_PNG, trigger="unknown_popup")
    assert d4.source == "system2"
    assert len(calls) == 3


def test_hourly_cap_and_should_escalate_window():
    clock, advance = _make_clock(10.0)
    calls = []

    def fake_transport(*_args):
        calls.append(1)
        return _vlm_response({"action": "noop", "reason": "ok", "confidence": 0.5})

    cfg = System2Config(
        url="http://127.0.0.1:11434",
        model="m",
        cooldown_s=20.0,
        max_calls_per_hour=2,
    )
    advisor = System2Advisor(cfg, clock=clock, transport=fake_transport)
    assert advisor.should_escalate("unknown_popup", screen_hash="h1")

    d1 = advisor.analyze(TINY_PNG, trigger="unknown_popup")
    assert d1.source == "system2"
    advance(1.0)
    d2 = advisor.analyze(OTHER_PNG, trigger="unknown_popup")
    assert d2.source == "system2"
    assert len(calls) == 2
    assert not advisor.should_escalate("ocr_failure", screen_hash="h3")

    d3 = advisor.analyze(TINY_PNG + b"\x01", trigger="ocr_failure")
    assert d3.action == "noop"
    assert d3.source == "rate_limited"
    assert len(calls) == 2

    # Advance past 1 hour: slots reopen.
    advance(3601.0)
    assert advisor.should_escalate("ocr_failure", screen_hash="h3")
    d4 = advisor.analyze(TINY_PNG + b"\x01", trigger="ocr_failure")
    assert d4.source == "system2"
    assert len(calls) == 3


def test_should_escalate_respects_per_hash_cooldown():
    clock, advance = _make_clock(50.0)
    cfg = System2Config(url="http://127.0.0.1:11434", model="m", cooldown_s=30.0)
    advisor = System2Advisor(cfg, clock=clock, transport=lambda *_: _vlm_response({"action": "noop"}))
    import hashlib

    h = hashlib.sha256(TINY_PNG).hexdigest()
    advisor.analyze(TINY_PNG, trigger="stuck_screen")
    assert not advisor.should_escalate("stuck_screen", screen_hash=h)
    assert advisor.should_escalate("stuck_screen", screen_hash="other-hash")
    advance(31.0)
    assert advisor.should_escalate("stuck_screen", screen_hash=h)


@pytest.mark.parametrize(
    ("x", "y"),
    [
        (-1, 100),
        (100, -1),
        (860, 100),
        (100, 672),
        (9999, 9999),
        (None, 100),
        (100, None),
        (True, 100),
        ("100", 100),
    ],
)
def test_out_of_bounds_or_invalid_tap_rejected_to_noop(x, y):
    cfg = System2Config(url="http://127.0.0.1:11434", model="m")
    advisor = System2Advisor(
        cfg,
        transport=lambda *_: _vlm_response({"action": "tap", "reason": "bad", "x": x, "y": y}),
    )
    decision = advisor.analyze(TINY_PNG, trigger="unknown_popup", screen_size=(860, 672))
    assert decision.action == "noop"
    assert decision.source == "error"
    assert decision.x is None and decision.y is None


def test_out_of_bounds_dismiss_coords_rejected_to_noop():
    cfg = System2Config(url="http://127.0.0.1:11434", model="m")
    advisor = System2Advisor(
        cfg,
        transport=lambda *_: _vlm_response({"action": "dismiss", "x": 900, "y": 50}),
    )
    decision = advisor.analyze(TINY_PNG, trigger="unknown_popup", screen_size=(860, 672))
    assert decision.action == "noop"
    assert decision.source == "error"


def test_unknown_action_rejected_to_noop():
    cfg = System2Config(url="http://127.0.0.1:11434", model="m")
    advisor = System2Advisor(
        cfg,
        transport=lambda *_: _vlm_response({"action": "shell_exec", "reason": "nope"}),
    )
    decision = advisor.analyze(TINY_PNG, trigger="unknown_popup")
    assert decision.action == "noop"
    assert decision.source == "error"
    assert "unknown action" in decision.reason


def test_secret_never_appears_in_logs_or_decision_on_errors(caplog):
    secret = "sk-" + "TOP-SECRET-987654321"
    cfg = System2Config(
        url="http://127.0.0.1:11434",
        model="m",
        api_key=secret,
        cooldown_s=0.0,
    )

    def http_fail(*_args):
        raise urllib.error.HTTPError(
            "http://127.0.0.1:11434/v1/chat/completions",
            401,
            f"bad key {secret}",
            {},
            None,
        )

    advisor = System2Advisor(cfg, transport=http_fail)
    with caplog.at_level(logging.WARNING, logger="farmbot.system2"):
        decision = advisor.analyze(
            TINY_PNG,
            trigger="unknown_popup",
            recall_fn=lambda _: (_ for _ in ()).throw(RuntimeError(f"boom {secret}")),
        )
    assert decision.action == "noop"
    assert decision.source == "error"
    assert secret not in caplog.text
    assert secret not in repr(decision)
    assert "<hidden>" in caplog.text


def test_http_json_and_network_errors_degrade_safely(monkeypatch):
    cfg = System2Config(url="http://127.0.0.1:11434", model="m", cooldown_s=0.0)
    advisor = System2Advisor(cfg)

    def _opener_with(fn):
        class _FakeOpener:
            def open(self, *_args, **_kwargs):
                return fn()

        return lambda *_handlers: _FakeOpener()

    def raise_urlerror():
        raise urllib.error.URLError("connection refused")

    monkeypatch.setattr(urllib.request, "build_opener", _opener_with(raise_urlerror))
    d1 = advisor.analyze(TINY_PNG, trigger="stuck_screen")
    assert d1.action == "noop" and d1.source == "error"

    monkeypatch.setattr(
        urllib.request,
        "build_opener",
        _opener_with(lambda: _FakeResponse(b"not-json-at-all")),
    )
    d2 = advisor.analyze(TINY_PNG, trigger="stuck_screen")
    assert d2.action == "noop" and d2.source == "error"

    monkeypatch.setattr(
        urllib.request,
        "build_opener",
        _opener_with(lambda: _FakeResponse(json.dumps(_vlm_response("just plain prose")).encode("utf-8"))),
    )
    d3 = advisor.analyze(TINY_PNG, trigger="stuck_screen")
    assert d3.action == "noop" and d3.source == "error"

    monkeypatch.setattr(
        urllib.request,
        "build_opener",
        _opener_with(lambda: _FakeResponse(b'{"choices": []}')),
    )
    d4 = advisor.analyze(TINY_PNG, trigger="stuck_screen")
    assert d4.action == "noop" and d4.source == "error"


def test_concurrent_calls_do_not_overshoot_hourly_budget():
    barrier = threading.Barrier(4)
    lock = threading.Lock()
    call_count = 0

    def slow_transport(*_args):
        nonlocal call_count
        with lock:
            call_count += 1
        return _vlm_response({"action": "noop", "reason": "ok"})

    cfg = System2Config(
        url="http://127.0.0.1:11434",
        model="m",
        cooldown_s=0.0,
        max_calls_per_hour=2,
    )
    advisor = System2Advisor(cfg, transport=slow_transport)
    results: list[System2Decision] = []

    def worker(idx: int) -> None:
        barrier.wait()
        results.append(advisor.analyze(TINY_PNG + bytes([idx]), trigger="stuck_screen"))

    threads = [threading.Thread(target=worker, args=(i,)) for i in range(4)]
    for t in threads:
        t.start()
    for t in threads:
        t.join()

    assert call_count == 2
    assert sum(1 for d in results if d.source == "system2") == 2
    assert sum(1 for d in results if d.source == "rate_limited") == 2


def test_build_shared_context_duck_typed_and_bounded():
    assert "recent_events: none" in build_shared_context([], "unknown_popup")
    events = [
        {"ts": i, "kind": "step", "screen": "home", "message": "x" * 400}
        for i in range(25)
    ]
    events.append("plain string event")
    summary = build_shared_context(events, "ocr_failure")
    assert "trigger=ocr_failure" in summary
    assert "plain string event" in summary
    assert len(summary) <= 4_000
    assert {"unknown_popup", "ocr_failure", "stuck_screen", "chrome_intruder"} == ALLOWED_TRIGGERS
