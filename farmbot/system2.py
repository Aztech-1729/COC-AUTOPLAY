"""Optional System 2 VLM advisor paired with local System 1 vision.

System 1 stays the fast local path (ONNX/OpenCV template checks). Only when
an allowed escalation trigger fires (``unknown_popup``, ``ocr_failure``,
``stuck_screen``, ``chrome_intruder``) may :class:`System2Advisor` send a
single OpenAI-compatible vision chat-completions request (Ollama, vLLM,
LM Studio, or a cloud endpoint) for a strict, allowlisted JSON decision.

Disabled cleanly whenever ``COCFARM_VLM_URL`` or ``COCFARM_VLM_MODEL`` is
unset. Uses Python stdlib only (``urllib.request``, ``json``, ``hashlib``,
``base64``) and degrades safely to ``noop`` on any disabled, rate-limited,
network, or parsing failure without logging secrets.
"""

from __future__ import annotations

import base64
import hashlib
import http.client
import json
import logging
import math
import os
import re
import threading
import time
import urllib.error
import urllib.request
from collections import OrderedDict, deque
from collections.abc import Callable, Iterable, Mapping
from dataclasses import dataclass, field, replace
from typing import Any
from urllib.parse import urlparse

from farmbot import __version__

log = logging.getLogger(__name__)

ALLOWED_TRIGGERS = frozenset({"unknown_popup", "ocr_failure", "stuck_screen", "chrome_intruder"})
ALLOWED_ACTIONS = frozenset({"noop", "dismiss", "tap", "back", "relaunch_game", "ocr_text"})
ALLOWED_SOURCES = frozenset({"system2", "disabled", "cached", "rate_limited", "error"})

DEFAULT_TIMEOUT_S = 15.0
DEFAULT_COOLDOWN_S = 30.0
DEFAULT_MAX_CALLS_PER_HOUR = 20
DEFAULT_SCREEN_SIZE = (860, 672)

HOUR_SECONDS = 3600.0
MAX_RESPONSE_BYTES = 2_000_000
MAX_FRAME_BYTES = 10_000_000
MAX_CACHE_ENTRIES = 128
MAX_CONTEXT_EVENTS = 16
MAX_CONTEXT_LEN = 4_000
MAX_RECALL_LEN = 1_500
MAX_REASON_LEN = 240
MAX_TEXT_LEN = 500
MAX_TOKENS = 256

LOOPBACK_HOSTS = frozenset({"localhost", "127.0.0.1", "::1"})

_THINK_BLOCK_RE = re.compile(r"<think>.*?</think>", re.DOTALL | re.IGNORECASE)
_CODE_FENCE_RE = re.compile(r"^\s*```(?:json)?\s*(.*?)\s*```\s*$", re.DOTALL | re.IGNORECASE)

SYSTEM_PROMPT = (
    "You are the System 2 visual fallback for an Android game automation bot (Clash of Clans). "
    "Analyze the screenshot and context, then respond with a single JSON object matching this "
    "strict schema:\n"
    '{"action": one of ["noop", "dismiss", "tap", "back", "relaunch_game", "ocr_text"], '
    '"reason": short string, '
    '"x": integer pixel x within screen bounds or null, '
    '"y": integer pixel y within screen bounds or null, '
    '"text": string (extracted text for ocr_text, else ""), '
    '"confidence": number between 0.0 and 1.0}.\n'
    "Rules:\n"
    "- Return JSON only, with no markdown or extra prose.\n"
    "- Never invent coordinates outside the given width x height.\n"
    '- If uncertain, choose {"action": "noop", "reason": "...", "x": null, "y": null, '
    '"text": "", "confidence": 0.0}.\n'
    "- For \"tap\", both x and y must be integers pointing to the target button center.\n"
    "- For \"chrome_intruder\" or a foreign app covering the game, prefer \"back\" or "
    "\"relaunch_game\".\n"
    "- For \"unknown_popup\", prefer \"dismiss\" or \"tap\" on its close button (X/Cancel/OK).\n"
    "- For \"ocr_failure\", prefer \"ocr_text\" with the exact visible text."
)


def _is_valid_http_url(url: str) -> bool:
    """Return True if ``url`` is a syntactically valid http(s) URL with a host."""
    raw = (url or "").strip()
    if not raw or any(ch.isspace() for ch in raw):
        return False
    parsed = urlparse(raw)
    if parsed.scheme.lower() not in ("http", "https") or not parsed.netloc or not parsed.hostname:
        return False
    try:
        _ = parsed.port
    except ValueError:
        return False
    return True


def _build_endpoint(url: str) -> str:
    """Validate and normalize an OpenAI-compatible chat completions endpoint URL."""
    raw = (url or "").strip()
    if not _is_valid_http_url(raw):
        raise ValueError("VLM URL must use http:// or https:// with a valid host")
    parsed = urlparse(raw)
    scheme = parsed.scheme.lower()
    trimmed = raw.rstrip("/")
    path_lower = parsed.path.rstrip("/").lower()
    if path_lower.endswith("/chat/completions"):
        endpoint = trimmed
    elif path_lower.endswith("/v1"):
        endpoint = f"{parsed.scheme}://{parsed.netloc}{parsed.path.rstrip('/')}/chat/completions"
        if parsed.query:
            endpoint = f"{endpoint}?{parsed.query}"
    else:
        endpoint = f"{parsed.scheme}://{parsed.netloc}{parsed.path.rstrip('/')}/v1/chat/completions"
        if parsed.query:
            endpoint = f"{endpoint}?{parsed.query}"
    if scheme == "http" and (parsed.hostname or "").lower() not in LOOPBACK_HOSTS:
        log.warning(
            "System2 VLM at %s uses unencrypted HTTP; screenshots leave this PC in the clear",
            parsed.hostname,
        )
    return endpoint


def _safe_url_label(url: str) -> str:
    """Return a log-safe scheme://host(:port) label without credentials, query, or tokens."""
    parsed = urlparse((url or "").strip())
    if not parsed.scheme or not parsed.hostname:
        return "<invalid-url>"
    try:
        port = f":{parsed.port}" if parsed.port is not None else ""
    except ValueError:
        port = ""
    return f"{parsed.scheme.lower()}://{parsed.hostname}{port}"


def _has_control_chars(value: str) -> bool:
    """Return True if ``value`` contains CR or LF characters (header injection risk)."""
    return "\r" in value or "\n" in value


def _redact_secret(text: str, secret: str) -> str:
    """Scrub ``secret`` (if set) from ``text`` before logging or returning it."""
    if not secret:
        return text
    return text.replace(secret, "<hidden>")


def _parse_float_env(env: Mapping[str, str], name: str, default: float, *, minimum: float) -> float:
    raw = env.get(name, "").strip()
    if not raw:
        return default
    try:
        value = float(raw)
    except ValueError:
        log.warning("Invalid %s value; using default %s", name, default)
        return default
    if not math.isfinite(value) or value < minimum:
        log.warning("Out-of-range %s value; using default %s", name, default)
        return default
    return value


def _parse_int_env(env: Mapping[str, str], name: str, default: int, *, minimum: int) -> int:
    raw = env.get(name, "").strip()
    if not raw:
        return default
    try:
        value = int(raw)
    except ValueError:
        log.warning("Invalid %s value; using default %s", name, default)
        return default
    if value < minimum:
        log.warning("Out-of-range %s value; using default %s", name, default)
        return default
    return value


@dataclass(frozen=True)
class System2Config:
    """Environment-driven configuration for the optional System 2 VLM advisor."""

    url: str = ""
    model: str = ""
    api_key: str = field(default="", repr=False)
    timeout_s: float = DEFAULT_TIMEOUT_S
    cooldown_s: float = DEFAULT_COOLDOWN_S
    max_calls_per_hour: int = DEFAULT_MAX_CALLS_PER_HOUR

    @classmethod
    def from_env(cls, env: Mapping[str, str] | None = None) -> System2Config:
        """Build a :class:`System2Config` from ``COCFARM_VLM_*`` environment variables."""
        source = os.environ if env is None else env
        raw_api_key = source.get("COCFARM_VLM_API_KEY", "")
        if _has_control_chars(raw_api_key):
            log.warning("Invalid COCFARM_VLM_API_KEY containing newline characters; System2 disabled")
            api_key = raw_api_key
        else:
            api_key = raw_api_key.strip()
        return cls(
            url=source.get("COCFARM_VLM_URL", "").strip(),
            model=source.get("COCFARM_VLM_MODEL", "").strip(),
            api_key=api_key,
            timeout_s=_parse_float_env(source, "COCFARM_VLM_TIMEOUT", DEFAULT_TIMEOUT_S, minimum=0.1),
            cooldown_s=_parse_float_env(
                source, "COCFARM_VLM_COOLDOWN", DEFAULT_COOLDOWN_S, minimum=0.0
            ),
            max_calls_per_hour=_parse_int_env(
                source, "COCFARM_VLM_MAX_CALLS_PER_HOUR", DEFAULT_MAX_CALLS_PER_HOUR, minimum=0
            ),
        )

    @property
    def enabled(self) -> bool:
        """True only when model is set, URL is valid http(s), and api_key has no CR/LF."""
        return (
            bool(self.model.strip())
            and _is_valid_http_url(self.url)
            and not _has_control_chars(self.api_key)
        )

    def endpoint_url(self) -> str:
        """Return the validated chat-completions URL, raising ``ValueError`` if invalid."""
        return _build_endpoint(self.url)


@dataclass(frozen=True)
class System2Decision:
    """Validated structured action returned by :class:`System2Advisor`."""

    action: str = "noop"
    reason: str = ""
    x: int | None = None
    y: int | None = None
    text: str = ""
    confidence: float = 0.0
    source: str = "system2"

    def __post_init__(self) -> None:
        if self.action not in ALLOWED_ACTIONS:
            raise ValueError(f"Unsupported System 2 action: {self.action!r}")
        if self.source not in ALLOWED_SOURCES:
            raise ValueError(f"Unsupported System 2 source: {self.source!r}")


def _truncate(value: str, limit: int) -> str:
    clean = " ".join(value.split())
    if len(clean) <= limit:
        return clean
    return clean[: max(0, limit - 3)] + "..."


def _event_to_line(item: object) -> str:
    if isinstance(item, str):
        return _truncate(item, 240)
    if isinstance(item, Mapping):
        parts = []
        for key in ("ts", "kind", "screen", "message"):
            val = item.get(key)
            if val is not None and val != "":
                parts.append(f"{key}={_truncate(str(val), 120)}")
        if parts:
            return ", ".join(parts)
        return _truncate(json.dumps(dict(item), default=str, ensure_ascii=False), 240)
    parts = []
    for attr in ("ts", "kind", "screen", "message"):
        val = getattr(item, attr, None)
        if val is not None and val != "":
            parts.append(f"{attr}={_truncate(str(val), 120)}")
    if parts:
        return ", ".join(parts)
    return _truncate(str(item), 240)


def build_shared_context(recent_events: Iterable[object] | None, trigger: str) -> str:
    """Format duck-typed ``RollingContext.snapshot()`` events into a compact summary."""
    header = f"trigger={trigger}"
    if recent_events is None:
        return f"{header}\nrecent_events: none"
    lines: list[str] = []
    for item in list(recent_events)[-MAX_CONTEXT_EVENTS:]:
        line = _event_to_line(item)
        if line:
            lines.append(f"- {line}")
    if not lines:
        return f"{header}\nrecent_events: none"
    kept: list[str] = []
    budget = MAX_CONTEXT_LEN - len(header) - 20
    # Keep the newest events if the formatted summary exceeds budget.
    for line in reversed(lines):
        cost = len(line) + 1
        if kept and cost > budget:
            break
        if cost > budget:
            kept.append(line[: max(0, budget)])
            break
        kept.append(line)
        budget -= cost
    kept.reverse()
    return f"{header}\nrecent_events:\n" + "\n".join(kept)


def _encode_frame_png(frame: Any) -> bytes:
    """Normalize PNG bytes or a BGR numpy ndarray into bounded PNG bytes."""
    if isinstance(frame, bytes | bytearray | memoryview):
        data = bytes(frame)
        if not data:
            raise ValueError("Empty frame bytes")
        if len(data) > MAX_FRAME_BYTES:
            raise ValueError("Frame exceeds maximum allowed size")
        return data
    import cv2

    ok, buf = cv2.imencode(".png", frame)
    if not ok:
        raise ValueError("Failed to encode frame as PNG")
    data = buf.tobytes()
    if len(data) > MAX_FRAME_BYTES:
        raise ValueError("Encoded frame exceeds maximum allowed size")
    return data


def _extract_content_text(response: dict[str, Any]) -> str:
    choices = response.get("choices")
    if not isinstance(choices, list) or not choices:
        raise ValueError("Missing choices in VLM response")
    first = choices[0]
    if not isinstance(first, dict):
        raise ValueError("Malformed choice entry in VLM response")
    message = first.get("message")
    if not isinstance(message, dict):
        raise ValueError("Missing message in VLM response")
    content = message.get("content")
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        chunks = [
            part["text"]
            for part in content
            if isinstance(part, dict) and isinstance(part.get("text"), str)
        ]
        if chunks:
            return "\n".join(chunks)
    raise ValueError("Missing text content in VLM response")


def _decode_json_object(text: str) -> dict[str, Any]:
    cleaned = _THINK_BLOCK_RE.sub("", text).strip()
    fence = _CODE_FENCE_RE.match(cleaned)
    if fence:
        cleaned = fence.group(1).strip()
    try:
        data = json.loads(cleaned)
    except json.JSONDecodeError:
        start = cleaned.find("{")
        if start < 0:
            raise
        data, _ = json.JSONDecoder().raw_decode(cleaned[start:])
    if not isinstance(data, dict):
        raise ValueError("VLM JSON output must be an object")
    return data


def _parse_coord(value: object, *, upper: int) -> int | None:
    if value is None:
        return None
    if isinstance(value, bool) or not isinstance(value, int | float):
        return None
    if not math.isfinite(value):
        return None
    coord = round(value)
    if coord < 0 or coord >= upper:
        return None
    return coord


def _parse_decision(response: dict[str, Any], screen_size: tuple[int, int]) -> System2Decision:
    width, height = screen_size
    data = _decode_json_object(_extract_content_text(response))

    action = data.get("action")
    if not isinstance(action, str) or action not in ALLOWED_ACTIONS:
        return System2Decision(
            action="noop",
            reason=_truncate(f"rejected unknown action: {action!r}", MAX_REASON_LEN),
            source="error",
        )

    raw_reason = data.get("reason", "")
    reason = _truncate(str(raw_reason), MAX_REASON_LEN) if raw_reason is not None else ""
    raw_text_field = data.get("text", "")
    text = _truncate(str(raw_text_field), MAX_TEXT_LEN) if raw_text_field is not None else ""

    raw_conf = data.get("confidence", 0.0)
    if isinstance(raw_conf, bool) or not isinstance(raw_conf, int | float) or not math.isfinite(raw_conf):
        confidence = 0.0
    else:
        confidence = max(0.0, min(1.0, float(raw_conf)))

    raw_x = data.get("x")
    raw_y = data.get("y")
    x: int | None = None
    y: int | None = None

    if action == "tap":
        x = _parse_coord(raw_x, upper=width)
        y = _parse_coord(raw_y, upper=height)
        if x is None or y is None:
            return System2Decision(
                action="noop",
                reason="rejected out-of-bounds or invalid tap coordinates",
                source="error",
            )
    elif action == "dismiss" and (raw_x is not None or raw_y is not None):
        x = _parse_coord(raw_x, upper=width)
        y = _parse_coord(raw_y, upper=height)
        if x is None or y is None:
            return System2Decision(
                action="noop",
                reason="rejected out-of-bounds or invalid dismiss coordinates",
                source="error",
            )

    return System2Decision(
        action=action,
        reason=reason,
        x=x,
        y=y,
        text=text,
        confidence=confidence,
        source="system2",
    )


class _NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    """Refuse HTTP redirects so Authorization headers cannot follow off-origin redirects."""

    def redirect_request(self, req: Any, fp: Any, code: int, msg: str, headers: Any, newurl: str) -> None:
        raise urllib.error.HTTPError(req.full_url, code, "redirect refused", headers, fp)


def _post_json(
    url: str,
    headers: Mapping[str, str],
    payload: dict[str, Any],
    timeout: float,
) -> dict[str, Any]:
    body = json.dumps(payload).encode("utf-8")
    request = urllib.request.Request(url, data=body, headers=dict(headers), method="POST")
    host = (urlparse(url).hostname or "").lower()
    has_proxy_env = any(
        os.environ.get(k)
        for k in ("HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy")
    )
    handlers: list[urllib.request.BaseHandler] = [_NoRedirectHandler()]
    # Bypass system proxies for loopback VLM servers (Ollama/vLLM/LM Studio) when proxy vars exist.
    if host in LOOPBACK_HOSTS and has_proxy_env:
        handlers.append(urllib.request.ProxyHandler({}))
    opener = urllib.request.build_opener(*handlers)
    with opener.open(request, timeout=timeout) as response:  # nosec B310
        raw = response.read(MAX_RESPONSE_BYTES + 1)
        if len(raw) > MAX_RESPONSE_BYTES:
            raise ValueError("VLM response exceeded maximum allowed size")
        data = json.loads(raw or b"{}")
    if not isinstance(data, dict):
        raise ValueError("VLM response body must be a JSON object")
    return data


def _format_recalled(recalled: object) -> str:
    if recalled is None or recalled in ("", []):
        return ""
    if isinstance(recalled, str):
        return _truncate(recalled, MAX_RECALL_LEN)
    if isinstance(recalled, Iterable) and not isinstance(recalled, bytes | bytearray):
        lines = [_event_to_line(item) for item in list(recalled)[:10]]
        return _truncate("\n".join(line for line in lines if line), MAX_RECALL_LEN)
    return _truncate(str(recalled), MAX_RECALL_LEN)


def _valid_screen_size(screen_size: tuple[int, int]) -> bool:
    if not isinstance(screen_size, tuple) or len(screen_size) != 2:
        return False
    width, height = screen_size
    return (
        isinstance(width, int)
        and isinstance(height, int)
        and not isinstance(width, bool)
        and not isinstance(height, bool)
        and width > 0
        and height > 0
    )


class System2Advisor:
    """Rate-limited, cached System 2 VLM fallback advisor."""

    def __init__(
        self,
        config: System2Config | None = None,
        *,
        clock: Callable[[], float] = time.monotonic,
        transport: Callable[[str, Mapping[str, str], dict[str, Any], float], dict[str, Any]] | None = None,
    ) -> None:
        self.config = System2Config.from_env() if config is None else config
        self._clock = clock
        self._transport = _post_json if transport is None else transport
        self._lock = threading.Lock()
        self._call_times: deque[float] = deque()
        self._last_by_hash: OrderedDict[tuple[str, str], float] = OrderedDict()
        self._cache: OrderedDict[tuple[str, str], tuple[float, System2Decision]] = OrderedDict()

    def _prune_unlocked(self, now: float) -> None:
        while self._call_times and now - self._call_times[0] >= HOUR_SECONDS:
            self._call_times.popleft()
        cutoff = max(self.config.cooldown_s, 0.0)
        if cutoff > 0:
            # Sweep expired entries first so LRU eviction never drops a live entry before an expired one.
            expired_hashes = [key for key, ts in self._last_by_hash.items() if now - ts >= cutoff]
            for key in expired_hashes:
                self._last_by_hash.pop(key, None)
            expired_cache = [key for key, (ts, _) in self._cache.items() if now - ts >= cutoff]
            for key in expired_cache:
                self._cache.pop(key, None)
        while len(self._last_by_hash) > MAX_CACHE_ENTRIES:
            self._last_by_hash.popitem(last=False)
        while len(self._cache) > MAX_CACHE_ENTRIES:
            self._cache.popitem(last=False)

    def should_escalate(self, trigger: str, *, screen_hash: str | None = None) -> bool:
        """Whether ``trigger`` may escalate to System 2 right now."""
        if not self.config.enabled or trigger not in ALLOWED_TRIGGERS:
            return False
        if self.config.max_calls_per_hour <= 0:
            return False
        now = self._clock()
        with self._lock:
            self._prune_unlocked(now)
            if len(self._call_times) >= self.config.max_calls_per_hour:
                return False
            if screen_hash and self.config.cooldown_s > 0:
                last = self._last_by_hash.get((trigger, screen_hash))
                if last is not None and now - last < self.config.cooldown_s:
                    return False
        return True

    def _reserve_or_cached(
        self,
        cache_key: tuple[str, str],
        now: float,
    ) -> tuple[str, System2Decision | None]:
        """Return ``("cached", decision)``, ``("rate_limited", None)``, or ``("call", None)``."""
        with self._lock:
            self._prune_unlocked(now)
            if self.config.cooldown_s > 0:
                cached = self._cache.get(cache_key)
                if cached is not None and now - cached[0] < self.config.cooldown_s:
                    self._cache.move_to_end(cache_key)
                    return "cached", replace(cached[1], source="cached")
                last = self._last_by_hash.get(cache_key)
                if last is not None and now - last < self.config.cooldown_s:
                    return "rate_limited", None
            if (
                self.config.max_calls_per_hour <= 0
                or len(self._call_times) >= self.config.max_calls_per_hour
            ):
                return "rate_limited", None
            # Reserve slot before network I/O so concurrent callers cannot overshoot limits.
            self._call_times.append(now)
            self._last_by_hash[cache_key] = now
            self._last_by_hash.move_to_end(cache_key)
            while len(self._last_by_hash) > MAX_CACHE_ENTRIES:
                self._last_by_hash.popitem(last=False)
            return "call", None

    def _store_cache(self, cache_key: tuple[str, str], now: float, decision: System2Decision) -> None:
        if self.config.cooldown_s <= 0:
            return
        with self._lock:
            self._cache[cache_key] = (now, decision)
            self._cache.move_to_end(cache_key)
            self._prune_unlocked(now)

    def analyze(
        self,
        frame: Any,
        *,
        trigger: str,
        context_summary: str = "",
        screen_size: tuple[int, int] = DEFAULT_SCREEN_SIZE,
        recall_fn: Callable[[str], object] | None = None,
    ) -> System2Decision:
        """Analyze a frame via the configured VLM, degrading safely to ``noop``."""
        if not self.config.enabled:
            if _has_control_chars(self.config.api_key):
                log.warning("System2 disabled: API key contains newline characters")
                reason = "invalid VLM API key"
            elif self.config.url and self.config.model:
                reason = "invalid VLM URL scheme"
            else:
                reason = "system2 disabled"
            return System2Decision(action="noop", reason=reason, source="disabled")

        if trigger not in ALLOWED_TRIGGERS:
            return System2Decision(
                action="noop",
                reason=_truncate(f"disallowed trigger: {trigger}", MAX_REASON_LEN),
                source="error",
            )

        if not _valid_screen_size(screen_size):
            return System2Decision(
                action="noop",
                reason="invalid screen size",
                source="error",
            )

        try:
            endpoint = self.config.endpoint_url()
        except ValueError as exc:
            log.warning("System2 VLM configuration error: %s", exc)
            return System2Decision(action="noop", reason="invalid VLM URL", source="disabled")

        try:
            png_bytes = _encode_frame_png(frame)
        except Exception as exc:
            safe_err = _redact_secret(str(exc), self.config.api_key)
            log.warning("System2 frame encoding failed: %s", safe_err)
            return System2Decision(
                action="noop",
                reason=_truncate(f"frame encoding failed: {safe_err}", MAX_REASON_LEN),
                source="error",
            )

        frame_hash = hashlib.sha256(png_bytes).hexdigest()
        cache_key = (trigger, frame_hash)
        now = self._clock()
        status, cached_decision = self._reserve_or_cached(cache_key, now)
        if status == "cached" and cached_decision is not None:
            return cached_decision
        if status == "rate_limited":
            return System2Decision(
                action="noop",
                reason="system2 cooldown or hourly limit reached",
                source="rate_limited",
            )

        recalled_text = ""
        if callable(recall_fn):
            try:
                recalled_text = _format_recalled(recall_fn(trigger))
            except Exception as exc:
                safe_err = _redact_secret(str(exc), self.config.api_key)
                log.warning("System2 recall_fn failed for trigger=%s: %s", trigger, safe_err)

        width, height = screen_size
        user_parts = [f"Trigger: {trigger}", f"Screen size: {width}x{height}"]
        if context_summary.strip():
            user_parts.append(f"Context:\n{_truncate(context_summary, MAX_CONTEXT_LEN)}")
        if recalled_text:
            user_parts.append(f"History recall:\n{recalled_text}")
        user_text = "\n\n".join(user_parts)

        b64_png = base64.b64encode(png_bytes).decode("ascii")
        payload: dict[str, Any] = {
            "model": self.config.model,
            "messages": [
                {"role": "system", "content": SYSTEM_PROMPT},
                {
                    "role": "user",
                    "content": [
                        {"type": "text", "text": user_text},
                        {
                            "type": "image_url",
                            "image_url": {"url": f"data:image/png;base64,{b64_png}"},
                        },
                    ],
                },
            ],
            "temperature": 0.0,
            "max_tokens": MAX_TOKENS,
            "response_format": {"type": "json_object"},
        }
        headers = {
            "Content-Type": "application/json",
            "User-Agent": f"COCFARM/{__version__}",
        }
        if self.config.api_key:
            headers["Authorization"] = f"Bearer {self.config.api_key}"

        url_label = _safe_url_label(endpoint)
        try:
            response = self._transport(endpoint, headers, payload, self.config.timeout_s)
        except urllib.error.HTTPError as exc:
            safe_reason = _redact_secret(str(exc.reason), self.config.api_key)
            log.warning("System2 VLM HTTP %s from %s: %s", exc.code, url_label, safe_reason)
            return System2Decision(
                action="noop",
                reason=_truncate(f"HTTP {exc.code} from VLM", MAX_REASON_LEN),
                source="error",
            )
        except (urllib.error.URLError, TimeoutError, ConnectionError, http.client.HTTPException) as exc:
            safe_err = _redact_secret(str(exc), self.config.api_key)
            log.warning("System2 VLM request failed for %s: %s", url_label, safe_err)
            return System2Decision(
                action="noop",
                reason=_truncate(f"VLM request failed: {safe_err}", MAX_REASON_LEN),
                source="error",
            )
        except Exception as exc:
            safe_err = _redact_secret(str(exc), self.config.api_key)
            log.warning("System2 VLM transport error for %s: %s", url_label, safe_err)
            return System2Decision(
                action="noop",
                reason=_truncate(f"VLM transport error: {safe_err}", MAX_REASON_LEN),
                source="error",
            )

        try:
            decision = _parse_decision(response, screen_size)
        except (ValueError, json.JSONDecodeError, TypeError, KeyError) as exc:
            safe_err = _redact_secret(str(exc), self.config.api_key)
            log.warning("System2 VLM returned invalid decision payload: %s", safe_err)
            return System2Decision(
                action="noop",
                reason=_truncate(f"invalid VLM response: {safe_err}", MAX_REASON_LEN),
                source="error",
            )

        if decision.source == "system2":
            self._store_cache(cache_key, now, decision)
        return decision
