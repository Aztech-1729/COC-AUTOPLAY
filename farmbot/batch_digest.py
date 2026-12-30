"""Pure batch digest formatting and opt-in Discord webhook delivery.

Formats a completed account batch summary dictionary into a concise,
Telegram/Discord-safe text digest with secrets and player tags scrubbed.
Network delivery is strictly opt-in via :func:`send_discord_webhook`;
nothing is ever sent automatically or in the background.
"""

from __future__ import annotations

import json
import logging
import re
import urllib.error
import urllib.request
from collections.abc import Iterable, Mapping
from typing import Any
from urllib.parse import urlsplit

log = logging.getLogger(__name__)

WEBHOOK_TIMEOUT = 10  # seconds
DISCORD_CONTENT_LIMIT = 2000

_DISCORD_WEBHOOK_HOSTS = frozenset({
    "discord.com",
    "discordapp.com",
    "ptb.discord.com",
    "canary.discord.com",
})
_DISCORD_WEBHOOK_PATH = re.compile(r"^/api/webhooks/(\d+)/([A-Za-z0-9_-]{10,})$")

# Patterns scrubbed from formatted output and error logs.
_WEBHOOK_URL_RE = re.compile(
    r"https?://(?:(?:ptb|canary)\.)?discord(?:app)?\.com/api/webhooks/[^\s\"'<>]+",
    re.IGNORECASE,
)
_TELEGRAM_TOKEN_RE = re.compile(r"\b(?:bot)?\d{6,12}:[A-Za-z0-9_-]{20,}\b")
_KEY_VALUE_SECRET_RE = re.compile(
    r"(?i)\b(token|api[_-]?key|secret|password|webhook(?:_url)?)\s*([:=])\s*([^\s,;]+)"
)
_BEARER_RE = re.compile(r"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]+")
# Clash of Clans player/clan tags use # plus [0289PYLQGRJCUV] containing at least one letter
# so plain numeric counters like "#12" are preserved.
_PLAYER_TAG_RE = re.compile(r"#(?=[0289PYLQGRJCUV]*[A-Za-z])[0289PYLQGRJCUV]{3,12}\b", re.IGNORECASE)

_SENSITIVE_KEYS = frozenset({
    "token",
    "telegram_token",
    "discord_token",
    "webhook",
    "webhook_url",
    "discord_webhook",
    "api_key",
    "apikey",
    "secret",
    "password",
    "player_tag",
    "clan_tag",
    "tag",
})


class _RedirectBlockedError(OSError):
    """Raised when a webhook endpoint attempts to redirect."""


class _NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise _RedirectBlockedError(f"HTTP {code} redirect rejected")


def _compact(value: int | float) -> str:
    """Format resource amounts concisely: 1950000 -> '1.95M', -96400 -> '-96.4k'."""
    num = round(value)
    sign, size = ("-" if num < 0 else ""), abs(num)
    if size < 1_000:
        return f"{sign}{size}"
    for scale, unit in ((1_000, "k"), (1_000_000, "M"), (1_000_000_000, "B")):
        text = f"{size / scale:.3g}"
        if float(text) < 1_000:
            return f"{sign}{text}{unit}"
    return f"{sign}{size / 1_000_000_000:.0f}B"


def _signed_compact(value: int | float) -> str:
    num = round(value)
    text = _compact(num)
    return f"+{text}" if num >= 0 else text


def _collect_secrets(data: Any) -> set[str]:
    found: set[str] = set()
    if isinstance(data, Mapping):
        for key, value in data.items():
            key_norm = str(key).strip().lower()
            if key_norm in _SENSITIVE_KEYS and isinstance(value, str):
                cleaned = value.strip()
                if len(cleaned) >= 3:
                    found.add(cleaned)
                    if cleaned.startswith("#"):
                        found.add(cleaned[1:])
            elif isinstance(value, (Mapping, list, tuple)):
                found.update(_collect_secrets(value))
    elif isinstance(data, (list, tuple)):
        for item in data:
            found.update(_collect_secrets(item))
    return found


def _scrub(text: str, extra_secrets: Iterable[str] = ()) -> str:
    out = _WEBHOOK_URL_RE.sub("<redacted-webhook>", text)
    out = _TELEGRAM_TOKEN_RE.sub("<redacted-token>", out)
    out = _BEARER_RE.sub("Bearer <redacted-token>", out)
    out = _KEY_VALUE_SECRET_RE.sub(lambda m: f"{m.group(1)}{m.group(2)}<redacted>", out)
    out = _PLAYER_TAG_RE.sub("<redacted-tag>", out)
    for secret in sorted(extra_secrets, key=len, reverse=True):
        if len(secret) >= 3 and secret in out:
            out = out.replace(secret, "<redacted>")
    return out


def _as_number(value: Any) -> float | None:
    if isinstance(value, bool) or value is None:
        return None
    if isinstance(value, (int, float)):
        return float(value)
    return None


def _format_item(item: Any) -> str:
    if isinstance(item, Mapping):
        name = str(item.get("name") or item.get("item") or "").strip()
        level = item.get("level")
        expires = item.get("expires_in") or item.get("expires")
        if name and level is not None:
            text = f"{name} (Lv {level})"
        elif name and expires:
            text = f"{name} ({expires})"
        else:
            text = name
        return text
    return str(item).strip()


def _format_list(value: Any, extra_secrets: set[str]) -> str | None:
    if value is None or isinstance(value, bool):
        return None
    if isinstance(value, (int, float)):
        count = int(value)
        return str(count) if count > 0 else None
    if isinstance(value, str):
        cleaned = _scrub(value.strip(), extra_secrets)
        return cleaned or None
    if isinstance(value, Iterable):
        items = [_scrub(_format_item(x), extra_secrets) for x in value]
        items = [x for x in items if x]
        return ", ".join(items) if items else None
    return None


def _extract_deltas(summary: Mapping[str, Any]) -> tuple[float | None, float | None, float | None]:
    nested = None
    for key in ("loot_delta", "resource_delta", "resources_delta", "delta"):
        cand = summary.get(key)
        if isinstance(cand, Mapping):
            nested = cand
            break

    gold = _as_number(summary.get("gold_delta"))
    elixir = _as_number(summary.get("elixir_delta"))
    dark = _as_number(summary.get("dark_delta"))
    if dark is None:
        dark = _as_number(summary.get("dark_elixir_delta"))

    if nested is not None:
        if gold is None:
            gold = _as_number(nested.get("gold"))
        if elixir is None:
            elixir = _as_number(nested.get("elixir"))
        if dark is None:
            dark = _as_number(nested.get("dark"))
        if dark is None:
            dark = _as_number(nested.get("dark_elixir"))

    return gold, elixir, dark


def _extract_upgrades(summary: Mapping[str, Any]) -> tuple[Any, Any]:
    heroes = summary.get("upgraded_heroes")
    buildings = summary.get("upgraded_buildings")
    nested = summary.get("upgrades")
    if isinstance(nested, Mapping):
        if heroes is None:
            heroes = nested.get("heroes")
        if buildings is None:
            buildings = nested.get("buildings")
    elif nested is not None and heroes is None and buildings is None:
        buildings = nested
    return heroes, buildings


def format_batch_digest(summary: dict) -> str:
    """Format a completed account batch summary for Telegram or Discord.

    Pure function: never mutates ``summary``, never performs I/O, and scrubs
    tokens, webhook URLs, and player/clan tags from the output.
    """
    if not isinstance(summary, Mapping):
        return "Batch Digest — Account"

    secrets = _collect_secrets(summary)

    raw_label = None
    for key in ("account_label", "account", "label", "name"):
        val = summary.get(key)
        if isinstance(val, str) and val.strip():
            raw_label = val.strip()
            break
    label = _scrub(raw_label, secrets) if raw_label else "Account"
    if not label or label == "<redacted-tag>":
        label = "Account"

    lines = [f"Batch Digest — {label}"]

    stars = _as_number(summary.get("stars"))
    if stars is None:
        stars = _as_number(summary.get("total_stars"))
    attacks = _as_number(summary.get("attacks"))
    if stars is not None:
        star_line = f"Stars: {int(stars)}"
        if attacks is not None:
            star_line += f" ({int(attacks)} attacks)"
        lines.append(star_line)
    elif attacks is not None:
        lines.append(f"Attacks: {int(attacks)}")

    avg_dmg = _as_number(summary.get("avg_dmg"))
    if avg_dmg is None:
        avg_dmg = _as_number(summary.get("avg_damage"))
    if avg_dmg is None:
        avg_dmg = _as_number(summary.get("avg_dmg_pct"))
    if avg_dmg is not None:
        lines.append(f"Avg Dmg: {avg_dmg:.1f}%")

    gold, elixir, dark = _extract_deltas(summary)
    if gold is not None or elixir is not None or dark is not None:
        parts = []
        if gold is not None:
            parts.append(f"G {_signed_compact(gold)}")
        if elixir is not None:
            parts.append(f"E {_signed_compact(elixir)}")
        if dark is not None:
            parts.append(f"D {_signed_compact(dark)}")
        lines.append("Loot Delta: " + " | ".join(parts))

    heroes_raw, buildings_raw = _extract_upgrades(summary)
    heroes = _format_list(heroes_raw, secrets)
    if heroes:
        lines.append(f"Upgraded Heroes: {heroes}")
    buildings = _format_list(buildings_raw, secrets)
    if buildings:
        lines.append(f"Upgraded Buildings: {buildings}")

    snacks = _format_list(summary.get("expiring_snacks"), secrets)
    if snacks:
        lines.append(f"Expiring Snacks: {snacks}")

    bundles_raw = summary.get("free_bundles_waiting")
    if bundles_raw is None:
        bundles_raw = summary.get("free_bundles")
    bundles = _format_list(bundles_raw, secrets)
    if bundles:
        lines.append(f"Free Bundles Waiting: {bundles}")

    snow_on = bool(summary.get("snow_on") or summary.get("snow_enabled") or summary.get("snow"))
    if snow_on:
        lines.append("WARNING: Snow: ON")

    return _scrub("\n".join(lines), secrets)


def _validate_discord_webhook_url(url: str) -> tuple[bool, str]:
    if not isinstance(url, str):
        return False, "webhook URL must be a string"
    cleaned = url.strip()
    if not cleaned or any(ch.isspace() for ch in cleaned):
        return False, "webhook URL is empty or contains whitespace"
    parts = urlsplit(cleaned)
    if parts.scheme.lower() != "https":
        return False, "webhook URL must use https"
    if parts.username is not None or parts.password is not None:
        return False, "webhook URL must not contain credentials"
    if parts.port is not None:
        return False, "webhook URL must not specify a custom port"
    host = (parts.hostname or "").lower()
    if host not in _DISCORD_WEBHOOK_HOSTS:
        return False, "webhook host is not an allowed Discord host"
    if parts.query or parts.fragment:
        return False, "webhook URL must not include query or fragment"
    match = _DISCORD_WEBHOOK_PATH.fullmatch(parts.path)
    if not match:
        return False, "webhook path is invalid"
    return True, match.group(2)


def send_discord_webhook(url: str, text: str) -> bool:
    """Send ``text`` to an allowlisted HTTPS Discord webhook URL.

    Opt-in only: call explicitly when the user requests delivery.
    Rejects non-HTTPS URLs, non-Discord hosts, query/fragment/credential tricks,
    and HTTP redirects. Uses a 10-second timeout and scrubs webhook URLs and
    tokens from all logged errors.
    """
    ok, detail = _validate_discord_webhook_url(url)
    if not ok:
        log.warning("Discord webhook rejected: %s", detail)
        return False

    webhook_token = detail
    cleaned_url = url.strip()
    safe_text = _scrub(str(text or ""), (cleaned_url, webhook_token))
    if not safe_text:
        log.warning("Discord webhook skipped: empty message")
        return False
    if len(safe_text) > DISCORD_CONTENT_LIMIT:
        safe_text = safe_text[: DISCORD_CONTENT_LIMIT - 1] + "…"

    body = json.dumps({"content": safe_text}).encode("utf-8")
    request = urllib.request.Request(
        cleaned_url,
        data=body,
        headers={
            "Content-Type": "application/json",
            "User-Agent": "COCFARM-BatchDigest/1.0",
        },
        method="POST",
    )
    opener = urllib.request.build_opener(_NoRedirectHandler())
    try:
        with opener.open(request, timeout=WEBHOOK_TIMEOUT) as response:
            status = getattr(response, "status", 200)
            return 200 <= int(status) < 300
    except _RedirectBlockedError as exc:
        log.warning("Discord webhook failed: %s", _scrub(str(exc), (cleaned_url, webhook_token)))
        return False
    except urllib.error.HTTPError as exc:
        log.warning(
            "Discord webhook failed: HTTP %s (%s)",
            exc.code,
            _scrub(str(exc.reason), (cleaned_url, webhook_token)),
        )
        return False
    except Exception as exc:
        log.warning("Discord webhook failed: %s", _scrub(str(exc), (cleaned_url, webhook_token)))
        return False
