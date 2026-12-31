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
import math
import os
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
CLASHKING_BASE_URL = "https://api.clashk.ing"
CLASHKING_SOURCE = "clashking_v2"
CLASHKING_TIMEOUT_SECONDS = 6.0
CONFIG_FILE = "coc_api.toml"
CACHE_FILE = "coc_api_cache.json"
WAR_CACHE_FILE = "coc_api_war_cache.json"
TOKEN_ENV_VAR = "COC_API_TOKEN"
DEFAULT_POLL_MINUTES = 5
MAX_BACKOFF_MINUTES = 60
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
    clashking_enabled: bool = False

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
            f"base_url={self.effective_base_url!r}, clashking_enabled={self.clashking_enabled!r}, token={tok})"
        )


@dataclass(frozen=True, slots=True)
class CocApiResult:
    success: bool
    player: dict[str, Any] | None
    status_code: int | None
    error_kind: str
    message: str


@dataclass(frozen=True, slots=True)
class CocApiWarResult:
    success: bool
    war: dict[str, Any] | None
    status_code: int | None
    error_kind: str
    message: str
    is_private_war_log: bool = False


@dataclass(frozen=True, slots=True)
class CocApiCapitalRaidResult:
    success: bool
    raid_season: dict[str, Any] | None
    status_code: int | None
    error_kind: str
    message: str


@dataclass(frozen=True, slots=True)
class ClashKingWarStatsResult:
    success: bool
    stats: dict[str, Any] | None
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


def build_current_war_url(base_url: str, raw_clan_tag: str) -> str:
    tag = normalize_player_tag(raw_clan_tag)
    if not tag:
        raise ValueError("Invalid Clash of Clans clan tag.")
    return f"{normalize_base_url(base_url)}/clans/{encode_player_tag(tag)}/currentwar"


def build_capital_raid_seasons_url(base_url: str, raw_clan_tag: str, *, limit: int = 1) -> str:
    tag = normalize_player_tag(raw_clan_tag)
    if not tag:
        raise ValueError("Invalid Clash of Clans clan tag.")
    clamped = max(1, min(10, int(limit)))
    return f"{normalize_base_url(base_url)}/clans/{encode_player_tag(tag)}/capitalraidseasons?limit={clamped}"


def build_clashking_war_stats_url(raw_player_tag: str, *, limit: int = 10) -> str:
    tag = normalize_player_tag(raw_player_tag)
    if not tag:
        raise ValueError("Invalid Clash of Clans player tag.")
    clamped = max(1, min(25, int(limit)))
    return f"{CLASHKING_BASE_URL}/v2/player/{encode_player_tag(tag)}/war/stats?limit={clamped}"


def compute_next_poll_delay_minutes(base_poll_minutes: int, consecutive_failures: int) -> int:
    clamped = max(1, min(60, int(base_poll_minutes)))
    if consecutive_failures <= 0:
        return clamped
    scaled = clamped * (2 ** min(int(consecutive_failures), 6))
    return min(scaled, MAX_BACKOFF_MINUTES)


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
    ck_enabled = bool(src["clashking_enabled"]) if isinstance(src.get("clashking_enabled"), bool) else False
    return CocApiConfig(
        enabled=enabled,
        token=token,
        poll_minutes=poll,
        base_url=base_url,
        clashking_enabled=ck_enabled,
    )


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
        f"clashking_enabled = {'true' if config.clashking_enabled else 'false'}\n"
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


def _as_float(value: Any) -> float:
    f = _as_finite_float_opt(value)
    return f if f is not None else 0.0


def _as_finite_float_opt(value: Any) -> float | None:
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        f = float(value)
        return f if math.isfinite(f) else None
    if isinstance(value, str):
        raw = value.strip()
        if raw.casefold() in ("", "nan", "infinity", "-infinity", "+infinity"):
            return None
        try:
            f = float(raw)
        except ValueError:
            return None
        return f if math.isfinite(f) else None
    return None


def _as_safe_int(value: Any) -> int:
    if isinstance(value, int) and not isinstance(value, bool):
        return value
    f = _as_finite_float_opt(value)
    return round(f) if f is not None else 0


def parse_clashking_war_stats_payload(
    data: dict[str, Any],
    *,
    player_tag: str | None = None,
    fetched_at: str | None = None,
) -> dict[str, Any] | None:
    """Aggregate verified ClashKing v2 ``/war/stats`` payload (handles Effect ``NaN``/``Infinity`` strings)."""
    if not isinstance(data, dict):
        return None
    items = data.get("items")
    if not isinstance(items, list):
        return None

    norm_tag = normalize_player_tag(player_tag)
    wars_tracked = 0
    total_attacks = 0
    three_stars = 0
    total_stars = 0
    destruction_sum = 0.0
    destruction_count = 0
    total_defenses = 0
    defense_stars_sum = 0

    for war in items:
        if not isinstance(war, dict):
            continue
        wars_tracked += 1
        if not norm_tag and isinstance(war.get("player"), dict):
            norm_tag = normalize_player_tag(war["player"].get("tag"))

        attacks = war.get("attacks")
        if isinstance(attacks, list):
            for atk in attacks:
                if not isinstance(atk, dict):
                    continue
                stars = max(0, min(3, _as_safe_int(atk.get("stars"))))
                total_attacks += 1
                total_stars += stars
                if stars == 3:
                    three_stars += 1
                pct = _as_finite_float_opt(atk.get("destructionPercentage"))
                if pct is not None:
                    destruction_sum += max(0.0, min(100.0, pct))
                    destruction_count += 1

        defenses = war.get("defenses")
        if isinstance(defenses, list):
            for df in defenses:
                if not isinstance(df, dict):
                    continue
                total_defenses += 1
                defense_stars_sum += max(0, min(3, _as_safe_int(df.get("stars"))))

    return {
        "player_tag": norm_tag,
        "wars_tracked": wars_tracked,
        "total_attacks": total_attacks,
        "three_stars": three_stars,
        "total_stars": total_stars,
        "avg_stars": (total_stars / total_attacks) if total_attacks > 0 else 0.0,
        "avg_destruction": (destruction_sum / destruction_count) if destruction_count > 0 else 0.0,
        "three_star_rate": (three_stars * 100.0 / total_attacks) if total_attacks > 0 else 0.0,
        "total_defenses": total_defenses,
        "avg_defense_stars": (defense_stars_sum / total_defenses) if total_defenses > 0 else 0.0,
        "fetched_at": fetched_at or datetime.now(UTC).isoformat(),
        "source": CLASHKING_SOURCE,
    }


def fetch_clashking_war_stats(
    raw_player_tag: str | None,
    *,
    limit: int = 10,
    timeout: float = CLASHKING_TIMEOUT_SECONDS,
    opener: Any | None = None,
) -> ClashKingWarStatsResult:
    """Read-only public ClashKing war stats lookup (never sends Authorization Bearer headers)."""
    tag = normalize_player_tag(raw_player_tag)
    if not tag:
        return ClashKingWarStatsResult(False, None, None, "invalid_tag", "Player tag is missing or invalid for ClashKing lookup.")

    url = build_clashking_war_stats_url(tag, limit=limit)
    req = urllib.request.Request(url, headers={"Accept": "application/json"}, method="GET")
    http = opener if opener is not None else urllib.request.build_opener(_NoRedirectHandler())
    try:
        with http.open(req, timeout=timeout) as resp:
            status = int(getattr(resp, "status", 200))
            body = resp.read(MAX_RESPONSE_BYTES + 1)
            if len(body) > MAX_RESPONSE_BYTES:
                return ClashKingWarStatsResult(False, None, status, "invalid_response", "ClashKing response exceeds limit.")
            if 300 <= status <= 399:
                return ClashKingWarStatsResult(False, None, status, "http_error", f"ClashKing HTTP {status} redirect refused.")
            if status == 404:
                return ClashKingWarStatsResult(False, None, status, "not_found", f"No ClashKing war history for {tag}.")
            if status == 429:
                return ClashKingWarStatsResult(False, None, status, "rate_limited", "ClashKing rate limited (429).")
            if not (200 <= status < 300):
                return ClashKingWarStatsResult(False, None, status, "http_error", f"ClashKing HTTP {status}.")
            try:
                raw_json = json.loads(body.decode("utf-8"))
            except (UnicodeDecodeError, ValueError) as exc:
                return ClashKingWarStatsResult(False, None, status, "invalid_response", f"Malformed ClashKing JSON ({exc}).")
            stats = parse_clashking_war_stats_payload(raw_json, player_tag=tag)
            if stats is None:
                return ClashKingWarStatsResult(False, None, status, "invalid_response", "Invalid ClashKing war stats payload.")
            return ClashKingWarStatsResult(
                True,
                stats,
                status,
                "none",
                f"ClashKing: {stats['wars_tracked']} wars, {stats['total_attacks']} atk",
            )
    except urllib.error.HTTPError as exc:
        code = int(exc.code)
        if code == 404:
            return ClashKingWarStatsResult(False, None, code, "not_found", f"No ClashKing war history for {tag}.")
        if code == 429:
            return ClashKingWarStatsResult(False, None, code, "rate_limited", "ClashKing rate limited (429).")
        return ClashKingWarStatsResult(False, None, code, "http_error", f"ClashKing HTTP {code}.")
    except TimeoutError:
        return ClashKingWarStatsResult(False, None, None, "timeout", "ClashKing request timed out.")
    except urllib.error.URLError as exc:
        if isinstance(exc.reason, TimeoutError):
            return ClashKingWarStatsResult(False, None, None, "timeout", "ClashKing request timed out.")
        return ClashKingWarStatsResult(False, None, None, "network_error", f"ClashKing unavailable ({type(exc.reason).__name__}).")
    except OSError as exc:
        return ClashKingWarStatsResult(False, None, None, "network_error", f"ClashKing unavailable ({type(exc).__name__}).")


def _parse_coc_timestamp(raw: Any) -> str | None:
    if not isinstance(raw, str) or not raw.strip():
        return None
    s = raw.strip()
    for fmt in ("%Y%m%dT%H%M%S.%fZ", "%Y%m%dT%H%M%SZ"):
        try:
            return datetime.strptime(s, fmt).replace(tzinfo=UTC).isoformat()
        except ValueError:
            pass
    try:
        dt = datetime.fromisoformat(s)
        if dt.tzinfo is None:
            dt = dt.replace(tzinfo=UTC)
        return dt.astimezone(UTC).isoformat()
    except ValueError:
        return None


def _parse_war_clan(parent: dict[str, Any], key: str) -> dict[str, Any] | None:
    el = parent.get(key)
    if not isinstance(el, dict):
        return None
    raw_tag = str(el.get("tag", "")).strip()
    name = str(el.get("name", "")).strip()
    if not raw_tag and not name:
        return None
    return {
        "tag": normalize_player_tag(raw_tag) if raw_tag else "",
        "name": name,
        "clan_level": _as_int(el.get("clanLevel")),
        "stars": _as_int(el.get("stars")),
        "destruction_percentage": _as_float(el.get("destructionPercentage")),
        "attacks": _as_int(el.get("attacks")),
    }


def parse_current_war_payload(data: dict[str, Any], *, fetched_at: str | None = None) -> dict[str, Any] | None:
    if not isinstance(data, dict):
        return None
    state = str(data.get("state", "")).strip()
    if not state:
        return None
    return {
        "state": state,
        "team_size": _as_int(data.get("teamSize")),
        "attacks_per_member": _as_int(data.get("attacksPerMember")),
        "preparation_start_time": _parse_coc_timestamp(data.get("preparationStartTime")),
        "start_time": _parse_coc_timestamp(data.get("startTime")),
        "end_time": _parse_coc_timestamp(data.get("endTime")),
        "clan": _parse_war_clan(data, "clan"),
        "opponent": _parse_war_clan(data, "opponent"),
        "war_log_private": False,
        "status_message": None,
        "fetched_at": fetched_at or datetime.now(UTC).isoformat(),
    }


def parse_capital_raid_season_payload(
    data: dict[str, Any],
    *,
    player_tag: str | None = None,
    fetched_at: str | None = None,
) -> dict[str, Any] | None:
    if not isinstance(data, dict):
        return None
    target: Any = data
    if "items" in data:
        items = data.get("items")
        if not isinstance(items, list) or not items:
            return None
        target = items[0]
    if not isinstance(target, dict):
        return None

    norm_player = normalize_player_tag(player_tag)
    player_progress: dict[str, Any] | None = None
    members = target.get("members")
    if norm_player and isinstance(members, list):
        for m in members:
            if not isinstance(m, dict):
                continue
            mtag = normalize_player_tag(m.get("tag"))
            if mtag == norm_player:
                player_progress = {
                    "tag": mtag,
                    "name": str(m.get("name", "")).strip(),
                    "attacks": _as_int(m.get("attacks")),
                    "attack_limit": _as_int(m.get("attackLimit")),
                    "bonus_attack_limit": _as_int(m.get("bonusAttackLimit")),
                    "capital_resources_looted": _as_int(m.get("capitalResourcesLooted")),
                }
                break

    return {
        "state": str(target.get("state", "unknown")).strip() or "unknown",
        "start_time": _parse_coc_timestamp(target.get("startTime")),
        "end_time": _parse_coc_timestamp(target.get("endTime")),
        "capital_total_loot": _as_int(target.get("capitalTotalLoot")),
        "raids_completed": _as_int(target.get("raidsCompleted")),
        "total_attacks": _as_int(target.get("totalAttacks")),
        "enemy_districts_destroyed": _as_int(target.get("enemyDistrictsDestroyed")),
        "offensive_reward": _as_int(target.get("offensiveReward")),
        "defensive_reward": _as_int(target.get("defensiveReward")),
        "player_progress": player_progress,
        "fetched_at": fetched_at or datetime.now(UTC).isoformat(),
    }


def _map_http_error(
    status_code: int,
    tag: str,
    raw_body: bytes,
    token: str,
    *,
    is_current_war: bool = False,
) -> CocApiResult:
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
    if (
        status_code == 403
        and is_current_war
        and reason.casefold() != "accessdenied.invalidauth"
        and "authorization" not in safe_msg.casefold()
    ):
        return CocApiResult(False, None, status_code, "private_war_log", "War log private")
    if status_code in (401, 403):
        detail = safe_msg or "verify Bearer token at developer.clashofclans.com."
        return CocApiResult(False, None, status_code, "unauthorized", f"Unauthorized ({status_code}): {detail}")
    if status_code == 404:
        label = "Clan" if is_current_war else "Player"
        return CocApiResult(False, None, status_code, "not_found", f"{label} {tag} not found (404).")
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


def _send_get_json(
    url: str,
    tag_label: str,
    *,
    token: str,
    timeout: float,
    opener: Any | None,
    is_current_war: bool = False,
) -> tuple[bool, Any, int | None, str, str]:
    req = urllib.request.Request(
        url,
        headers={
            "Authorization": f"Bearer {token}",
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
                return False, None, status, "invalid_response", "Response exceeds maximum allowed size."
            if 300 <= status <= 399 or not (200 <= status < 300):
                err = _map_http_error(status, tag_label, body, token, is_current_war=is_current_war)
                return False, None, err.status_code, err.error_kind, err.message
            try:
                raw_json = json.loads(body.decode("utf-8"))
            except (UnicodeDecodeError, ValueError) as exc:
                return False, None, status, "invalid_response", f"Malformed JSON ({exc})."
            return True, raw_json, status, "none", ""
    except urllib.error.HTTPError as exc:
        try:
            err_body = exc.read(64_000) if exc.fp is not None else b""
        except OSError:
            err_body = b""
        err = _map_http_error(int(exc.code), tag_label, err_body, token, is_current_war=is_current_war)
        return False, None, err.status_code, err.error_kind, err.message
    except TimeoutError:
        return False, None, None, "timeout", "API request timed out; keeping cached data."
    except urllib.error.URLError as exc:
        if isinstance(exc.reason, TimeoutError):
            return False, None, None, "timeout", "API request timed out; keeping cached data."
        safe = _sanitize(str(exc.reason), token)
        return False, None, None, "network_error", f"Network error: {safe}; keeping cached data."
    except OSError as exc:
        safe = _sanitize(str(exc), token)
        return False, None, None, "network_error", f"Network error: {safe}; keeping cached data."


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

    ok, raw_json, status, err_kind, err_msg = _send_get_json(
        build_player_url(base_url, tag),
        tag,
        token=effective_token,
        timeout=timeout,
        opener=opener,
    )
    if not ok:
        return CocApiResult(False, None, status, err_kind, err_msg)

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


def fetch_current_war(
    raw_clan_tag: str | None,
    *,
    token: str | None = None,
    base_url: str = DEFAULT_BASE_URL,
    timeout: float = DEFAULT_TIMEOUT_SECONDS,
    opener: Any | None = None,
) -> CocApiWarResult:
    """Fetch live clan war via ``GET /v1/clans/%23CLANTAG/currentwar``."""
    effective_token = (token or "").strip()
    if not effective_token:
        return CocApiWarResult(
            False, None, None, "missing_token",
            "API token not configured. Set COC_API_TOKEN or save a key from developer.clashofclans.com.",
        )
    if "\r" in effective_token or "\n" in effective_token:
        return CocApiWarResult(False, None, None, "unauthorized", "API token contains invalid newline/control characters.")

    clan_tag = normalize_player_tag(raw_clan_tag)
    if not clan_tag:
        return CocApiWarResult(
            False, None, None, "invalid_tag",
            "Clan tag is missing or invalid (expected format like #CLAN999).",
        )

    ok, raw_json, status, err_kind, err_msg = _send_get_json(
        build_current_war_url(base_url, clan_tag),
        clan_tag,
        token=effective_token,
        timeout=timeout,
        opener=opener,
        is_current_war=True,
    )
    if not ok:
        if status == 403 and err_kind == "private_war_log":
            priv = {
                "state": "privateWarLog",
                "war_log_private": True,
                "status_message": "War log private",
                "fetched_at": datetime.now(UTC).isoformat(),
            }
            return CocApiWarResult(False, priv, 403, "private_war_log", "War log private", is_private_war_log=True)
        return CocApiWarResult(False, None, status, err_kind, err_msg)

    war = parse_current_war_payload(raw_json)
    if war is None:
        return CocApiWarResult(False, None, status, "invalid_response", "Invalid currentwar JSON payload from Clash of Clans API.")
    return CocApiWarResult(True, war, status, "none", f"War state: {war['state']}")


def fetch_capital_raid_seasons(
    raw_clan_tag: str | None,
    *,
    player_tag: str | None = None,
    limit: int = 1,
    token: str | None = None,
    base_url: str = DEFAULT_BASE_URL,
    timeout: float = DEFAULT_TIMEOUT_SECONDS,
    opener: Any | None = None,
) -> CocApiCapitalRaidResult:
    """Fetch latest capital raid season via ``GET /v1/clans/%23CLANTAG/capitalraidseasons?limit=1``."""
    effective_token = (token or "").strip()
    if not effective_token:
        return CocApiCapitalRaidResult(
            False, None, None, "missing_token",
            "API token not configured. Set COC_API_TOKEN or save a key from developer.clashofclans.com.",
        )
    if "\r" in effective_token or "\n" in effective_token:
        return CocApiCapitalRaidResult(False, None, None, "unauthorized", "API token contains invalid newline/control characters.")

    clan_tag = normalize_player_tag(raw_clan_tag)
    if not clan_tag:
        return CocApiCapitalRaidResult(
            False, None, None, "invalid_tag",
            "Clan tag is missing or invalid (expected format like #CLAN999).",
        )

    ok, raw_json, status, err_kind, err_msg = _send_get_json(
        build_capital_raid_seasons_url(base_url, clan_tag, limit=limit),
        clan_tag,
        token=effective_token,
        timeout=timeout,
        opener=opener,
    )
    if not ok:
        return CocApiCapitalRaidResult(False, None, status, err_kind, err_msg)

    raid = parse_capital_raid_season_payload(raw_json, player_tag=player_tag)
    if raid is None:
        return CocApiCapitalRaidResult(False, None, status, "invalid_response", "No capital raid season data returned by Clash of Clans API.")
    return CocApiCapitalRaidResult(True, raid, status, "none", f"Capital raid: {raid['state']}")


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


def write_war_cache(instance_dir: Path | str, war_cache: dict[str, Any]) -> Path:
    folder = Path(instance_dir)
    target = folder / WAR_CACHE_FILE
    encoded = json.dumps(war_cache, ensure_ascii=False, indent=2) + "\n"
    _atomic_write_text(target, encoded, prefix=".coc_api_war_cache.")
    return target


def read_war_cache(instance_dir: Path | str) -> dict[str, Any] | None:
    path = Path(instance_dir) / WAR_CACHE_FILE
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
    include_war_and_raids: bool = True,
    clashking_opener: Any | None = None,
) -> CocApiResult:
    """Fetch and atomically cache live API data (plus optional clan war, capital raid, and opt-in ClashKing stats)."""
    cfg_root = Path(workspace_root) if workspace_root is not None else Path(instance_dir)
    cfg = load_config(cfg_root)
    tok = cfg.resolve_effective_token(env_token)
    tag = normalize_player_tag(player_tag) if player_tag else discover_player_tag(instance_dir)
    result = fetch_player(tag, token=tok, base_url=cfg.effective_base_url, timeout=timeout, opener=opener)
    if result.success and result.player is not None:
        write_cache(instance_dir, result.player)
        if include_war_and_raids:
            clan = result.player.get("clan")
            clan_tag = normalize_player_tag(clan.get("tag")) if isinstance(clan, dict) else ""
            clan_name = str(clan.get("name", "")).strip() if isinstance(clan, dict) else ""
            effective_player_tag = str(result.player.get("tag") or tag)
            prev = read_war_cache(instance_dir)
            ck_stats = prev.get("clashking_war_stats") if isinstance(prev, dict) else None
            if cfg.clashking_enabled:
                ck_res = fetch_clashking_war_stats(effective_player_tag, opener=clashking_opener)
                if ck_res.success and ck_res.stats is not None:
                    ck_stats = ck_res.stats
            if clan_tag:
                war_res = fetch_current_war(clan_tag, token=tok, base_url=cfg.effective_base_url, timeout=timeout, opener=opener)
                raid_res = fetch_capital_raid_seasons(
                    clan_tag,
                    player_tag=effective_player_tag,
                    token=tok,
                    base_url=cfg.effective_base_url,
                    timeout=timeout,
                    opener=opener,
                )
                cache_payload: dict[str, Any] = {
                    "clan_tag": clan_tag,
                    "clan_name": clan_name,
                    "player_tag": effective_player_tag,
                    "current_war": (
                        war_res.war
                        if (war_res.success or war_res.is_private_war_log) and war_res.war is not None
                        else (prev.get("current_war") if isinstance(prev, dict) and prev.get("clan_tag") == clan_tag else None)
                    ),
                    "capital_raid": (
                        raid_res.raid_season
                        if raid_res.success and raid_res.raid_season is not None
                        else (prev.get("capital_raid") if isinstance(prev, dict) and prev.get("clan_tag") == clan_tag else None)
                    ),
                    "clashking_war_stats": ck_stats,
                    "fetched_at": datetime.now(UTC).isoformat(),
                    "source": OFFICIAL_SOURCE,
                }
                write_war_cache(instance_dir, cache_payload)
            else:
                write_war_cache(
                    instance_dir,
                    {
                        "clan_tag": "",
                        "clan_name": "",
                        "player_tag": effective_player_tag,
                        "current_war": None,
                        "capital_raid": None,
                        "clashking_war_stats": ck_stats,
                        "fetched_at": datetime.now(UTC).isoformat(),
                        "source": OFFICIAL_SOURCE,
                    },
                )
    return result
