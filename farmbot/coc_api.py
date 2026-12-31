"""Optional zero-dependency client for the Official Clash of Clans Developer API.

Uses Python's standard library (``urllib`` + ``tomllib`` + ``json``) only.
- Reads Bearer JWT from ``COC_API_TOKEN`` env var first, else gitignored ``coc_api.toml``.
- Supports optional ``base_url`` in ``coc_api.toml`` (default: ``https://api.clashofclans.com/v1``).
- Disables HTTP redirects so Bearer tokens cannot leak across redirect targets.
- Handles Oct 2025 Ranked Battles ``leagueTier`` with fallback to legacy ``league``.
- Classifies raw ``troops[]`` into normal troops, siege machines, pets, and Builder Base troops.
- Writes normalized ``coc_api_cache.json`` atomically inside each account instance directory.
"""

from __future__ import annotations

import json
import os
import socket
import tempfile
import tomllib
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

DEFAULT_BASE_URL = "https://api.clashofclans.com/v1"
CONFIG_FILE = "coc_api.toml"
CACHE_FILE = "coc_api_cache.json"
TOKEN_ENV_VAR = "COC_API_TOKEN"
DEFAULT_POLL_MINUTES = 5
DEFAULT_TIMEOUT_SECONDS = 12.0
OFFICIAL_SOURCE = "official_api"
MAX_RESPONSE_BYTES = 2_000_000

SIEGE_MACHINE_NAMES: frozenset[str] = frozenset(
    {
        "Wall Wrecker",
        "Battle Blimp",
        "Stone Slammer",
        "Siege Barracks",
        "Log Launcher",
        "Flame Flinger",
        "Battle Drill",
        "Troop Launcher",
        "Sky Wagon",
    }
)
_SIEGE_NAMES_CF: frozenset[str] = frozenset(n.casefold() for n in SIEGE_MACHINE_NAMES)

PET_NAMES: frozenset[str] = frozenset(
    {
        "L.A.S.S.I",
        "Mighty Yak",
        "Electro Owl",
        "Unicorn",
        "Phoenix",
        "Poison Lizard",
        "Diggy",
        "Frosty",
        "Spirit Fox",
        "Angry Jelly",
        "Sneezy",
        "Greedy Raven",
    }
)
_PET_NAMES_CF: frozenset[str] = frozenset(n.casefold() for n in PET_NAMES)


@dataclass(frozen=True, slots=True)
class CocApiConfig:
    enabled: bool = False
    token: str = ""
    poll_minutes: int = DEFAULT_POLL_MINUTES
    base_url: str = DEFAULT_BASE_URL

    def resolve_effective_token(self, env_token: str | None = None) -> str:
        env_val = os.environ.get(TOKEN_ENV_VAR, "") if env_token is None else env_token
        if env_val and env_val.strip():
            return env_val.strip()
        return self.token.strip()

    @property
    def effective_poll_minutes(self) -> int:
        return max(1, min(60, int(self.poll_minutes)))

    @property
    def effective_base_url(self) -> str:
        return normalize_base_url(self.base_url)

    def __repr__(self) -> str:
        tok = "(set)" if self.token.strip() else "(unset)"
        return (
            f"CocApiConfig(enabled={self.enabled!r}, poll_minutes={self.effective_poll_minutes}, "
            f"base_url={self.effective_base_url!r}, token={tok})"
        )


@dataclass(frozen=True, slots=True)
class CocApiResult:
    success: bool
    player: dict[str, Any] | None
    status_code: int | None
    error_kind: str
    message: str


class _NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    """Refuse 3xx redirects so Authorization Bearer headers never leak."""

    def redirect_request(self, req: Any, fp: Any, code: int, msg: str, headers: Any, newurl: str) -> None:
        return None


def normalize_base_url(raw_url: str | None) -> str:
    if not raw_url or not str(raw_url).strip():
        return DEFAULT_BASE_URL
    cleaned = str(raw_url).strip().rstrip("/")
    parsed = urllib.parse.urlsplit(cleaned)
    if parsed.scheme.lower() not in ("https", "http"):
        return DEFAULT_BASE_URL
    if not parsed.hostname or parsed.username or parsed.password:
        return DEFAULT_BASE_URL
    return cleaned


def normalize_player_tag(raw_tag: str | None) -> str:
    if not raw_tag:
        return ""
    compact = "".join(ch for ch in str(raw_tag) if not ch.isspace()).upper()
    if not compact:
        return ""
    if not compact.startswith("#"):
        compact = "#" + compact
    if len(compact) < 2:
        return ""
    for ch in compact[1:]:
        if not (("0" <= ch <= "9") or ("A" <= ch <= "Z")):
            return ""
    return compact


def encode_player_tag(normalized_tag: str) -> str:
    return urllib.parse.quote(normalized_tag, safe="")


def build_player_url(base_url: str, raw_tag: str) -> str:
    tag = normalize_player_tag(raw_tag)
    if not tag:
        raise ValueError("Invalid Clash of Clans player tag.")
    return f"{normalize_base_url(base_url)}/players/{encode_player_tag(tag)}"


def _escape_toml_string(value: str) -> str:
    return (
        str(value)
        .replace("\\", "\\\\")
        .replace('"', '\\"')
        .replace("\r", "")
        .replace("\n", "")
    )


def _sanitize(text: str, token: str) -> str:
    cleaned = text.replace(token, "<hidden>") if token else text
    return cleaned[:260] + "…" if len(cleaned) > 260 else cleaned


def load_config(workspace_root: Path | str) -> CocApiConfig:
    return load_config_file(Path(workspace_root) / CONFIG_FILE)


def load_config_file(path: Path | str) -> CocApiConfig:
    cfg_path = Path(path)
    if not cfg_path.is_file():
        return CocApiConfig()
    try:
        parsed = tomllib.loads(cfg_path.read_text(encoding="utf-8-sig"))
    except (OSError, UnicodeDecodeError, ValueError):
        return CocApiConfig()
    section = parsed.get("coc_api")
    src = section if isinstance(section, dict) else parsed
    enabled = bool(src["enabled"]) if isinstance(src.get("enabled"), bool) else False
    raw_poll = src.get("poll_minutes", DEFAULT_POLL_MINUTES)
    poll = max(1, min(60, int(raw_poll))) if isinstance(raw_poll, (int, float)) and not isinstance(raw_poll, bool) else DEFAULT_POLL_MINUTES
    token = str(src.get("token", "")).strip() if isinstance(src.get("token"), str) else ""
    base_url = normalize_base_url(src.get("base_url")) if isinstance(src.get("base_url"), str) else DEFAULT_BASE_URL
    return CocApiConfig(enabled=enabled, token=token, poll_minutes=poll, base_url=base_url)


def save_config(workspace_root: Path | str, config: CocApiConfig) -> Path:
    return save_config_file(Path(workspace_root) / CONFIG_FILE, config)


def save_config_file(path: Path | str, config: CocApiConfig) -> Path:
    target = Path(path)
    target.parent.mkdir(parents=True, exist_ok=True)
    clean_tok = "" if ("\r" in config.token or "\n" in config.token) else config.token.strip()
    content = (
        "# Official Clash of Clans API config (gitignored — NEVER commit tokens!)\n"
        "# Create a free IP-bound key at https://developer.clashofclans.com/\n"
        f"# Environment variable {TOKEN_ENV_VAR} takes priority over token below.\n"
        f"enabled = {'true' if config.enabled else 'false'}\n"
        f"poll_minutes = {config.effective_poll_minutes}\n"
        f'base_url = "{_escape_toml_string(config.effective_base_url)}"\n'
        f'token = "{_escape_toml_string(clean_tok)}"\n'
    )
    _atomic_write_text(target, content, prefix=".coc_api.")
    return target


def _atomic_write_text(target: Path, content: str, *, prefix: str) -> None:
    target.parent.mkdir(parents=True, exist_ok=True)
    temp_path: Path | None = None
    try:
        with tempfile.NamedTemporaryFile(
            mode="w",
            encoding="utf-8",
            newline="\n",
            dir=target.parent,
            prefix=prefix,
            suffix=".tmp",
            delete=False,
        ) as fh:
            temp_path = Path(fh.name)
            fh.write(content)
            fh.flush()
            os.fsync(fh.fileno())
        os.replace(temp_path, target)
    except BaseException:
        if temp_path is not None:
            temp_path.unlink(missing_ok=True)
        raise


def _parse_league(obj: dict[str, Any], key: str, *, is_league_tier: bool) -> dict[str, Any] | None:
    el = obj.get(key)
    if not isinstance(el, dict):
        return None
    name = str(el.get("name", "")).strip()
    if not name:
        return None
    icons = el.get("iconUrls")
    icon_url: str | None = None
    if isinstance(icons, dict):
        for k in ("small", "tiny", "medium", "large"):
            val = icons.get(k)
            if isinstance(val, str) and val.strip():
                icon_url = val.strip()
                break
    raw_id = el.get("id")
    return {
        "id": int(raw_id) if isinstance(raw_id, int) and not isinstance(raw_id, bool) else None,
        "name": name,
        "icon_url": icon_url,
        "is_league_tier": is_league_tier,
    }


def _parse_items(parent: dict[str, Any], key: str) -> list[dict[str, Any]]:
    raw_list = parent.get(key)
    if not isinstance(raw_list, list):
        return []
    out: list[dict[str, Any]] = []
    for item in raw_list:
        if not isinstance(item, dict):
            continue
        name = str(item.get("name", "")).strip()
        if not name:
            continue
        out.append(
            {
                "name": name,
                "level": _as_int(item.get("level")),
                "max_level": _as_int(item.get("maxLevel")),
                "village": str(item.get("village", "home")).strip() or "home",
                "super_troop_is_active": bool(item.get("superTroopIsActive") is True),
            }
        )
    return out


def _as_int(value: Any) -> int:
    return int(value) if isinstance(value, int) and not isinstance(value, bool) else 0


def _as_opt_int(value: Any) -> int | None:
    return int(value) if isinstance(value, int) and not isinstance(value, bool) else None


def parse_player_payload(data: dict[str, Any], *, fetched_at: str | None = None) -> dict[str, Any] | None:
    """Normalize raw Official CoC API player JSON into the shared cache schema."""
    if not isinstance(data, dict):
        return None
    raw_tag = str(data.get("tag", "")).strip()
    th = _as_int(data.get("townHallLevel"))
    if not raw_tag or th <= 0:
        return None

    tag = normalize_player_tag(raw_tag) or raw_tag
    role_raw = data.get("role")
    role = str(role_raw).strip() if isinstance(role_raw, str) and role_raw.strip() else None

    clan_obj = data.get("clan")
    clan: dict[str, Any] | None = None
    if isinstance(clan_obj, dict):
        clan_name = str(clan_obj.get("name", "")).strip()
        clan_tag = normalize_player_tag(str(clan_obj.get("tag", "")))
        badge_url: str | None = None
        badges = clan_obj.get("badgeUrls")
        if isinstance(badges, dict):
            for k in ("medium", "small", "large"):
                val = badges.get(k)
                if isinstance(val, str) and val.strip():
                    badge_url = val.strip()
                    break
        if clan_name or clan_tag:
            clan = {
                "tag": clan_tag,
                "name": clan_name,
                "level": _as_int(clan_obj.get("clanLevel")),
                "role": role,
                "badge_url": badge_url,
            }

    # Oct 2025 Ranked Battles update: prefer leagueTier over legacy league.
    league = _parse_league(data, "leagueTier", is_league_tier=True) or _parse_league(
        data, "league", is_league_tier=False
    )

    bb_league_obj = data.get("builderBaseLeague")
    bb_league = (
        str(bb_league_obj.get("name", "")).strip() or None
        if isinstance(bb_league_obj, dict)
        else None
    )

    heroes: list[dict[str, Any]] = []
    raw_heroes = data.get("heroes")
    if isinstance(raw_heroes, list):
        for h in raw_heroes:
            if not isinstance(h, dict):
                continue
            name = str(h.get("name", "")).strip()
            if not name:
                continue
            heroes.append(
                {
                    "name": name,
                    "level": _as_int(h.get("level")),
                    "max_level": _as_int(h.get("maxLevel")),
                    "village": str(h.get("village", "home")).strip() or "home",
                    "equipment": _parse_items(h, "equipment"),
                }
            )

    hero_equipment = _parse_items(data, "heroEquipment")
    spells = _parse_items(data, "spells")

    troops: list[dict[str, Any]] = []
    sieges: list[dict[str, Any]] = []
    pets: list[dict[str, Any]] = []
    builder_troops: list[dict[str, Any]] = []
    seen_sieges: set[str] = set()
    seen_pets: set[str] = set()

    for item in _parse_items(data, "troops"):
        name_cf = item["name"].casefold()
        if item["village"].casefold() == "builderbase":
            builder_troops.append(item)
        elif name_cf in _SIEGE_NAMES_CF:
            if name_cf not in seen_sieges:
                seen_sieges.add(name_cf)
                sieges.append(item)
        elif name_cf in _PET_NAMES_CF:
            if name_cf not in seen_pets:
                seen_pets.add(name_cf)
                pets.append(item)
        else:
            troops.append(item)

    for siege in _parse_items(data, "siegeMachines"):
        key = siege["name"].casefold()
        if key not in seen_sieges:
            seen_sieges.add(key)
            sieges.append(siege)

    for pet in _parse_items(data, "heroPets"):
        key = pet["name"].casefold()
        if key not in seen_pets:
            seen_pets.add(key)
            pets.append(pet)

    war_pref_raw = data.get("warPreference")
    war_pref = str(war_pref_raw).strip() if isinstance(war_pref_raw, str) and war_pref_raw.strip() else None

    return {
        "tag": tag,
        "name": str(data.get("name", "")).strip(),
        "town_hall_level": th,
        "town_hall_weapon_level": _as_opt_int(data.get("townHallWeaponLevel")),
        "exp_level": _as_int(data.get("expLevel")),
        "trophies": _as_int(data.get("trophies")),
        "best_trophies": _as_int(data.get("bestTrophies")),
        "war_stars": _as_int(data.get("warStars")),
        "attack_wins": _as_int(data.get("attackWins")),
        "defense_wins": _as_int(data.get("defenseWins")),
        "donations": _as_int(data.get("donations")),
        "donations_received": _as_int(data.get("donationsReceived")),
        "clan_capital_contributions": _as_int(data.get("clanCapitalContributions")),
        "builder_hall_level": _as_opt_int(data.get("builderHallLevel")),
        "builder_base_trophies": _as_opt_int(data.get("builderBaseTrophies")),
        "best_builder_base_trophies": _as_opt_int(data.get("bestBuilderBaseTrophies")),
        "builder_base_league": bb_league,
        "role": role,
        "war_preference": war_pref,
        "clan": clan,
        "league": league,
        "heroes": heroes,
        "hero_equipment": hero_equipment,
        "troops": troops,
        "spells": spells,
        "siege_machines": sieges,
        "pets": pets,
        "builder_troops": builder_troops,
        "fetched_at": fetched_at or datetime.now(UTC).isoformat(),
        "source": OFFICIAL_SOURCE,
    }


def _map_http_error(status_code: int, tag: str, raw_body: bytes, token: str) -> CocApiResult:
    reason = ""
    api_msg = ""
    try:
        parsed = json.loads(raw_body.decode("utf-8", errors="replace"))
        if isinstance(parsed, dict):
            reason = str(parsed.get("reason", "")).strip()
            api_msg = str(parsed.get("message", "")).strip()
    except ValueError:
        pass
    safe_msg = _sanitize(api_msg, token)

    if status_code == 403 and reason.casefold() == "accessdenied.invalidip":
        detail = safe_msg or "Caller IP is not whitelisted on this key."
        return CocApiResult(
            success=False,
            player=None,
            status_code=status_code,
            error_kind="invalid_ip",
            message=f"IP mismatch (403): {detail} — update key at developer.clashofclans.com.",
        )
    if status_code in (401, 403):
        detail = safe_msg or "verify Bearer token at developer.clashofclans.com."
        return CocApiResult(False, None, status_code, "unauthorized", f"Unauthorized ({status_code}): {detail}")
    if status_code == 404:
        return CocApiResult(False, None, status_code, "not_found", f"Player {tag} not found (404).")
    if status_code == 429:
        return CocApiResult(False, None, status_code, "rate_limited", "Rate limited (429): backing off; keeping cached data.")
    if status_code == 503:
        return CocApiResult(False, None, status_code, "maintenance", "Clash of Clans API maintenance (503); keeping cached data.")
    if 300 <= status_code <= 399:
        return CocApiResult(
            False,
            None,
            status_code,
            "http_error",
            f"HTTP {status_code} redirect refused (Bearer token protection). Check base_url.",
        )
    detail = safe_msg or "request failed."
    return CocApiResult(False, None, status_code, "http_error", f"HTTP {status_code}: {detail}")


def fetch_player(
    raw_tag: str | None,
    *,
    token: str | None = None,
    base_url: str = DEFAULT_BASE_URL,
    timeout: float = DEFAULT_TIMEOUT_SECONDS,
    opener: Any | None = None,
) -> CocApiResult:
    """Fetch a live player snapshot via ``GET /v1/players/%23TAG``."""
    effective_token = (token or "").strip()
    if not effective_token:
        return CocApiResult(
            False,
            None,
            None,
            "missing_token",
            "API token not configured. Set COC_API_TOKEN or save a key from developer.clashofclans.com.",
        )
    if "\r" in effective_token or "\n" in effective_token:
        return CocApiResult(False, None, None, "unauthorized", "API token contains invalid newline/control characters.")

    tag = normalize_player_tag(raw_tag)
    if not tag:
        return CocApiResult(
            False,
            None,
            None,
            "invalid_tag",
            "Player tag is missing or invalid (expected format like #ABC12345).",
        )

    url = build_player_url(base_url, tag)
    req = urllib.request.Request(
        url,
        headers={
            "Authorization": f"Bearer {effective_token}",
            "Accept": "application/json",
        },
        method="GET",
    )
    http = opener if opener is not None else urllib.request.build_opener(_NoRedirectHandler())

    try:
        with http.open(req, timeout=timeout) as resp:
            status = int(getattr(resp, "status", 200))
            body = resp.read(MAX_RESPONSE_BYTES + 1)
            if len(body) > MAX_RESPONSE_BYTES:
                return CocApiResult(False, None, status, "invalid_response", "Response exceeds maximum allowed size.")
            if 300 <= status <= 399:
                return _map_http_error(status, tag, body, effective_token)
            if not (200 <= status < 300):
                return _map_http_error(status, tag, body, effective_token)
            try:
                raw_json = json.loads(body.decode("utf-8"))
            except (UnicodeDecodeError, ValueError) as exc:
                return CocApiResult(False, None, status, "invalid_response", f"Malformed player JSON ({exc}).")
            player = parse_player_payload(raw_json)
            if player is None:
                return CocApiResult(False, None, status, "invalid_response", "Invalid player JSON payload from Clash of Clans API.")
            return CocApiResult(
                True,
                player,
                status,
                "none",
                f"Synced {player['tag']} (TH{player['town_hall_level']})",
            )
    except urllib.error.HTTPError as exc:
        try:
            err_body = exc.read(64_000) if exc.fp is not None else b""
        except OSError:
            err_body = b""
        return _map_http_error(int(exc.code), tag, err_body, effective_token)
    except (TimeoutError, socket.timeout):
        return CocApiResult(False, None, None, "timeout", "API request timed out; keeping cached data.")
    except urllib.error.URLError as exc:
        if isinstance(exc.reason, (TimeoutError, socket.timeout)):
            return CocApiResult(False, None, None, "timeout", "API request timed out; keeping cached data.")
        safe = _sanitize(str(exc.reason), effective_token)
        return CocApiResult(False, None, None, "network_error", f"Network error: {safe}; keeping cached data.")
    except OSError as exc:
        safe = _sanitize(str(exc), effective_token)
        return CocApiResult(False, None, None, "network_error", f"Network error: {safe}; keeping cached data.")


def write_cache(instance_dir: Path | str, player: dict[str, Any]) -> Path:
    folder = Path(instance_dir)
    target = folder / CACHE_FILE
    encoded = json.dumps(player, ensure_ascii=False, indent=2) + "\n"
    _atomic_write_text(target, encoded, prefix=".coc_api_cache.")
    return target


def read_cache(instance_dir: Path | str) -> dict[str, Any] | None:
    path = Path(instance_dir) / CACHE_FILE
    if not path.is_file():
        return None
    try:
        parsed = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, UnicodeDecodeError, ValueError):
        return None
    return parsed if isinstance(parsed, dict) else None


def discover_player_tag(instance_dir: Path | str) -> str:
    """Read player tag from local ``extras.json`` or ``village.json``."""
    folder = Path(instance_dir)
    extras_path = folder / "extras.json"
    if extras_path.is_file():
        try:
            data = json.loads(extras_path.read_text(encoding="utf-8-sig"))
            if isinstance(data, dict):
                tag = normalize_player_tag(data.get("player_tag"))
                if tag:
                    return tag
        except (OSError, UnicodeDecodeError, ValueError):
            pass

    village_path = folder / "village.json"
    if village_path.is_file():
        try:
            data = json.loads(village_path.read_text(encoding="utf-8-sig"))
            export = data.get("export") if isinstance(data, dict) else None
            if isinstance(export, dict):
                tag = normalize_player_tag(export.get("tag"))
                if tag:
                    return tag
        except (OSError, UnicodeDecodeError, ValueError):
            pass
    return ""


def sync_account(
    instance_dir: Path | str,
    player_tag: str | None = None,
    *,
    workspace_root: Path | str | None = None,
    env_token: str | None = None,
    opener: Any | None = None,
    timeout: float = DEFAULT_TIMEOUT_SECONDS,
) -> CocApiResult:
    """Fetch and atomically cache live API data for one account instance."""
    cfg_root = Path(workspace_root) if workspace_root is not None else Path(instance_dir)
    cfg = load_config(cfg_root)
    tok = cfg.resolve_effective_token(env_token)
    tag = normalize_player_tag(player_tag) if player_tag else discover_player_tag(instance_dir)
    result = fetch_player(tag, token=tok, base_url=cfg.effective_base_url, timeout=timeout, opener=opener)
    if result.success and result.player is not None:
        write_cache(instance_dir, result.player)
    return result
