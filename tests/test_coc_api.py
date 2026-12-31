"""Unit tests for the zero-dependency Official CoC API helper (farmbot.coc_api)."""

from __future__ import annotations

import io
import json
import urllib.error
from pathlib import Path
from typing import Any

import pytest

from farmbot import coc_api

FAKE_TAG = "#ABC12345"
FAKE_TOKEN = "fake-jwt-token-for-pytest"

SAMPLE_PLAYER: dict[str, Any] = {
    "tag": FAKE_TAG,
    "name": "TestVillage",
    "townHallLevel": 17,
    "townHallWeaponLevel": 5,
    "expLevel": 215,
    "trophies": 5120,
    "bestTrophies": 5480,
    "warStars": 1412,
    "attackWins": 42,
    "defenseWins": 3,
    "builderHallLevel": 10,
    "builderBaseTrophies": 3850,
    "role": "coLeader",
    "clan": {"tag": "#CLAN999", "name": "Test Clan", "clanLevel": 22},
    "leagueTier": {"id": 105000030, "name": "Dragon League 30"},
    "league": {"id": 29000022, "name": "Legend League"},
    "builderBaseLeague": {"id": 44000020, "name": "Steel League I"},
    "heroes": [
        {
            "name": "Barbarian King",
            "level": 95,
            "maxLevel": 100,
            "village": "home",
            "equipment": [{"name": "Giant Gauntlet", "level": 27, "maxLevel": 27, "village": "home"}],
        }
    ],
    "heroEquipment": [
        {"name": "Giant Gauntlet", "level": 27, "maxLevel": 27, "village": "home"},
        {"name": "Rage Vial", "level": 18, "maxLevel": 18, "village": "home"},
    ],
    "troops": [
        {"name": "Barbarian", "level": 12, "maxLevel": 12, "village": "home"},
        {"name": "Sneaky Goblin", "level": 9, "maxLevel": 9, "village": "home", "superTroopIsActive": True},
        {"name": "Log Launcher", "level": 5, "maxLevel": 5, "village": "home"},
        {"name": "Spirit Fox", "level": 10, "maxLevel": 10, "village": "home"},
        {"name": "Raged Barbarian", "level": 20, "maxLevel": 20, "village": "builderBase"},
    ],
    "spells": [{"name": "Rage Spell", "level": 6, "maxLevel": 6, "village": "home"}],
}


class _FakeResponse:
    def __init__(self, body: bytes, status: int = 200) -> None:
        self._body = body
        self.status = status

    def read(self, n: int = -1) -> bytes:
        return self._body if n < 0 else self._body[:n]

    def __enter__(self) -> _FakeResponse:
        return self

    def __exit__(self, *args: object) -> bool:
        return False


class _StubOpener:
    def __init__(self, response: _FakeResponse | Exception) -> None:
        self._response = response
        self.last_request: Any = None
        self.calls = 0

    def open(self, req: Any, timeout: float = 12.0) -> _FakeResponse:
        self.calls += 1
        self.last_request = req
        if isinstance(self._response, Exception):
            raise self._response
        return self._response


def test_fetch_player_200_encodes_tag_and_classifies_troops() -> None:
    opener = _StubOpener(_FakeResponse(json.dumps(SAMPLE_PLAYER).encode("utf-8"), status=200))
    res = coc_api.fetch_player("  abc12345 ", token=FAKE_TOKEN, opener=opener)

    assert res.success is True
    assert res.status_code == 200
    assert res.error_kind == "none"
    assert opener.last_request.full_url == "https://api.clashofclans.com/v1/players/%23ABC12345"
    assert opener.last_request.get_header("Authorization") == f"Bearer {FAKE_TOKEN}"

    player = res.player
    assert player is not None
    assert player["tag"] == FAKE_TAG
    assert player["town_hall_level"] == 17
    assert player["league"]["name"] == "Dragon League 30"
    assert player["league"]["is_league_tier"] is True
    assert player["builder_base_league"] == "Steel League I"
    assert player["clan"]["name"] == "Test Clan"
    assert len(player["troops"]) == 2
    assert any(t["name"] == "Sneaky Goblin" and t["super_troop_is_active"] for t in player["troops"])
    assert [s["name"] for s in player["siege_machines"]] == ["Log Launcher"]
    assert [p["name"] for p in player["pets"]] == ["Spirit Fox"]
    assert [b["name"] for b in player["builder_troops"]] == ["Raged Barbarian"]
    assert len(player["hero_equipment"]) == 2
    assert player["heroes"][0]["equipment"][0]["name"] == "Giant Gauntlet"


def test_parse_player_falls_back_to_legacy_league() -> None:
    parsed = coc_api.parse_player_payload(
        {"tag": FAKE_TAG, "name": "Old", "townHallLevel": 14, "league": {"id": 29000020, "name": "Titan II"}}
    )
    assert parsed is not None
    assert parsed["league"]["name"] == "Titan II"
    assert parsed["league"]["is_league_tier"] is False


@pytest.mark.parametrize(
    ("code", "payload", "expected_kind", "expected_text"),
    [
        (
            403,
            {"reason": "accessDenied.invalidIp", "message": "denied from IP 203.0.113.42"},
            "invalid_ip",
            "203.0.113.42",
        ),
        (401, {"reason": "accessDenied"}, "unauthorized", "401"),
        (404, {"reason": "notFound"}, "not_found", FAKE_TAG),
        (429, {"reason": "requestThrottled"}, "rate_limited", "429"),
        (503, {"reason": "inMaintenance"}, "maintenance", "503"),
    ],
)
def test_fetch_player_http_errors_do_not_leak_token(
    code: int, payload: dict[str, str], expected_kind: str, expected_text: str
) -> None:
    body = json.dumps(payload).encode("utf-8")
    err = urllib.error.HTTPError("https://example.invalid", code, "err", {}, io.BytesIO(body))  # type: ignore[arg-type]
    opener = _StubOpener(err)
    res = coc_api.fetch_player(FAKE_TAG, token=FAKE_TOKEN, opener=opener)

    assert res.success is False
    assert res.status_code == code
    assert res.error_kind == expected_kind
    assert expected_text in res.message
    assert FAKE_TOKEN not in res.message


def test_fetch_player_missing_token_skips_network() -> None:
    opener = _StubOpener(_FakeResponse(b"{}"))
    res = coc_api.fetch_player(FAKE_TAG, token="", opener=opener)
    assert res.success is False
    assert res.error_kind == "missing_token"
    assert opener.calls == 0


def test_config_roundtrip_and_env_precedence(tmp_path: Path) -> None:
    cfg = coc_api.CocApiConfig(
        enabled=True,
        token="file-token",
        poll_minutes=15,
        base_url="https://cocproxy.royaleapi.dev/v1/",
    )
    coc_api.save_config(tmp_path, cfg)
    loaded = coc_api.load_config(tmp_path)

    assert loaded.enabled is True
    assert loaded.token == "file-token"
    assert loaded.effective_poll_minutes == 15
    assert loaded.effective_base_url == "https://cocproxy.royaleapi.dev/v1"
    assert "file-token" not in repr(loaded)
    assert loaded.resolve_effective_token("env-token") == "env-token"
    assert loaded.resolve_effective_token("") == "file-token"


def test_sync_account_discovers_tag_and_writes_cache(tmp_path: Path) -> None:
    ws = tmp_path / "ws"
    inst = ws / "instances" / "2"
    inst.mkdir(parents=True)
    (inst / "extras.json").write_text(json.dumps({"player_tag": "abc12345"}), encoding="utf-8")
    coc_api.save_config(ws, coc_api.CocApiConfig(enabled=True, token=FAKE_TOKEN))

    opener = _StubOpener(_FakeResponse(json.dumps(SAMPLE_PLAYER).encode("utf-8"), status=200))
    res = coc_api.sync_account(inst, workspace_root=ws, env_token="", opener=opener)
    assert res.success is True

    cached = coc_api.read_cache(inst)
    assert cached is not None
    assert cached["tag"] == FAKE_TAG
    assert cached["town_hall_level"] == 17

    # Fallback discovery from village.json when extras.json is absent.
    inst3 = ws / "instances" / "3"
    inst3.mkdir()
    (inst3 / "village.json").write_text(json.dumps({"export": {"tag": "#abc12345"}}), encoding="utf-8")
    assert coc_api.discover_player_tag(inst3) == FAKE_TAG


def test_parse_player_missing_both_leagues_is_none() -> None:
    parsed = coc_api.parse_player_payload({"tag": FAKE_TAG, "name": "Unranked", "townHallLevel": 16})
    assert parsed is not None
    assert parsed["league"] is None


def test_fetch_current_war_200_and_private_war_log() -> None:
    war_payload = {
        "state": "inWar",
        "teamSize": 15,
        "attacksPerMember": 2,
        "endTime": "20270101T100000.000Z",
        "clan": {"tag": "#CLAN999", "name": "Test Clan", "clanLevel": 22, "stars": 38, "destructionPercentage": 89.45},
        "opponent": {"tag": "#OPP888", "name": "Rival Clan", "clanLevel": 19, "stars": 34, "destructionPercentage": 84.1},
    }
    opener = _StubOpener(_FakeResponse(json.dumps(war_payload).encode("utf-8"), status=200))
    res = coc_api.fetch_current_war(" clan999 ", token=FAKE_TOKEN, opener=opener)
    assert res.success is True
    assert res.is_private_war_log is False
    assert opener.last_request.full_url == "https://api.clashofclans.com/v1/clans/%23CLAN999/currentwar"
    assert res.war is not None
    assert res.war["state"] == "inWar"
    assert res.war["opponent"]["name"] == "Rival Clan"
    assert res.war["clan"]["stars"] == 38

    priv_body = json.dumps({"reason": "accessDenied", "message": "Access denied"}).encode("utf-8")
    priv_err = urllib.error.HTTPError("https://example.invalid", 403, "Forbidden", {}, io.BytesIO(priv_body))  # type: ignore[arg-type]
    priv_res = coc_api.fetch_current_war("#CLAN999", token=FAKE_TOKEN, opener=_StubOpener(priv_err))
    assert priv_res.success is False
    assert priv_res.is_private_war_log is True
    assert priv_res.error_kind == "private_war_log"
    assert priv_res.message == "War log private"
    assert priv_res.war is not None
    assert priv_res.war["war_log_private"] is True


def test_fetch_capital_raid_seasons_matches_player_tag() -> None:
    raid_payload = {
        "items": [
            {
                "state": "ongoing",
                "capitalTotalLoot": 512340,
                "raidsCompleted": 8,
                "totalAttacks": 144,
                "members": [
                    {"tag": "#OTHER111", "name": "Other", "attacks": 6, "attackLimit": 5, "bonusAttackLimit": 1, "capitalResourcesLooted": 10000},
                    {"tag": "#ABC12345", "name": "TestVillage", "attacks": 5, "attackLimit": 5, "bonusAttackLimit": 1, "capitalResourcesLooted": 24800},
                ],
            }
        ]
    }
    opener = _StubOpener(_FakeResponse(json.dumps(raid_payload).encode("utf-8"), status=200))
    res = coc_api.fetch_capital_raid_seasons("#CLAN999", player_tag="abc12345", token=FAKE_TOKEN, opener=opener)
    assert res.success is True
    assert opener.last_request.full_url == "https://api.clashofclans.com/v1/clans/%23CLAN999/capitalraidseasons?limit=1"
    assert res.raid_season is not None
    assert res.raid_season["player_progress"]["capital_resources_looted"] == 24800
    assert res.raid_season["player_progress"]["attacks"] == 5


def test_fetch_clashking_war_stats_handles_nan_and_no_auth() -> None:
    ck_payload = {
        "items": [
            {
                "teamSize": 15,
                "player": {"tag": FAKE_TAG},
                "attacks": [
                    {"stars": 3, "destructionPercentage": 100},
                    {"stars": 2, "destructionPercentage": "NaN"},
                ],
                "defenses": [{"stars": "Infinity"}],
            }
        ]
    }
    opener = _StubOpener(_FakeResponse(json.dumps(ck_payload).encode("utf-8"), status=200))
    res = coc_api.fetch_clashking_war_stats("abc12345", limit=10, opener=opener)
    assert res.success is True
    assert opener.last_request.full_url == "https://api.clashk.ing/v2/player/%23ABC12345/war/stats?limit=10"
    assert opener.last_request.get_header("Authorization") is None
    assert res.stats is not None
    assert res.stats["wars_tracked"] == 1
    assert res.stats["total_attacks"] == 2
    assert res.stats["three_stars"] == 1
    assert res.stats["avg_destruction"] == 100.0
    assert res.stats["avg_defense_stars"] == 0.0


def test_backoff_and_war_cache_roundtrip(tmp_path: Path) -> None:
    assert coc_api.compute_next_poll_delay_minutes(5, 0) == 5
    assert coc_api.compute_next_poll_delay_minutes(5, 1) == 10
    assert coc_api.compute_next_poll_delay_minutes(5, 4) == 60

    payload = {"clan_tag": "#CLAN999", "current_war": {"state": "notInWar"}, "capital_raid": None}
    coc_api.write_war_cache(tmp_path, payload)
    loaded = coc_api.read_war_cache(tmp_path)
    assert loaded is not None
    assert loaded["clan_tag"] == "#CLAN999"
    assert loaded["current_war"]["state"] == "notInWar"
    (tmp_path / coc_api.WAR_CACHE_FILE).write_text("{bad", encoding="utf-8")
    assert coc_api.read_war_cache(tmp_path) is None


def test_config_clashking_roundtrip(tmp_path: Path) -> None:
    cfg = coc_api.CocApiConfig(enabled=True, token="tok", poll_minutes=7, clashking_enabled=True)
    coc_api.save_config(tmp_path, cfg)
    loaded = coc_api.load_config(tmp_path)
    assert loaded.clashking_enabled is True
    assert loaded.effective_poll_minutes == 7

