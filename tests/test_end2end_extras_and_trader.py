"""Unit tests for farmbot.extras, trader wiring, claim_trader_free config, and B.O.T.O's Shack."""

from __future__ import annotations

import json
from datetime import datetime
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import MagicMock

import pytest

from farmbot import bot as bot_mod, extras, gamedata
from farmbot.config import BotConfig, Config, dump_config, load_config
from farmbot.game import T
from farmbot.tasks import build_list, row_names, trader, upgrade


def _full_payload() -> dict:
    return {
        "source": "live_audit",
        "player_tag": "#EXAMPLE1",
        "xp_level": 210,
        "clan_name": "Forged 🛡️ Clan",
        "war_stars": 1450,
        "league": "Legend League",
        "gems": 1234,
        "raid_medals": 900,
        "league_medals": 320,
        "ranked_medals": 150,
        "ranked_medals_cap": 300,
        "fancy_currency": 45,
        "fancy_currency_cap": 100,
        "shiny_ore": 18500,
        "glowy_ore": 1200,
        "starry_ore": 85,
        "builder_base": {
            "bh_level": 10,
            "builders_free": 1,
            "builders_total": 2,
            "lab_free": 0,
            "lab_total": 1,
            "gold": 2500000,
            "elixir": 1900000,
            "trophies": 4200,
            "league": "Emerald II",
            "star_bonus_earned": 2,
            "star_bonus_total": 3,
            "clock_tower_free": True,
        },
        "helpers": [
            {"name": "Builder's Apprentice", "status": "ready", "detail": "Lv 8"},
            {"name": "Lab Assistant", "status": "cooldown", "detail": "4h left"},
        ],
        "alerts": [
            {"severity": "reward", "title": "Free Trader deal", "detail": "Weekly slot ready"},
        ],
        "magic_items_full": ["Wall Ring", "Training Potion"],
    }


def _fake_bot(claim_trader_free: bool) -> tuple[bot_mod.Bot, MagicMock]:
    cfg = Config(bot=BotConfig(claim_trader_free=claim_trader_free))
    game = MagicMock()
    fb = object.__new__(bot_mod.Bot)
    fb.config = cfg
    fb.game = game
    return fb, game


def test_claim_trader_free_defaults_false_and_round_trips(tmp_path: Path) -> None:
    assert BotConfig().claim_trader_free is False
    assert Config().bot.claim_trader_free is False

    cfg = Config(bot=BotConfig(claim_trader_free=True))
    toml_path = tmp_path / "farmbot.toml"
    toml_path.write_text(dump_config(cfg), encoding="utf-8")
    loaded = load_config(toml_path)
    assert loaded.bot.claim_trader_free is True

    cfg_off = Config(bot=BotConfig(claim_trader_free=False))
    toml_path.write_text(dump_config(cfg_off), encoding="utf-8")
    assert load_config(toml_path).bot.claim_trader_free is False


def test_trader_free_noop_when_disabled(monkeypatch: pytest.MonkeyPatch) -> None:
    fb, game = _fake_bot(claim_trader_free=False)
    avail = MagicMock(return_value=True)
    is_open = MagicMock(return_value=True)
    claim = MagicMock(return_value=True)
    monkeypatch.setattr(trader, "available", avail)
    monkeypatch.setattr(trader, "is_open", is_open)
    monkeypatch.setattr(trader, "claim_free_on_open_trader", claim)

    fb._trader_free()

    avail.assert_not_called()
    game.refresh.assert_not_called()
    is_open.assert_not_called()
    claim.assert_not_called()
    game.tap.assert_not_called()


def test_trader_free_noop_when_templates_unavailable(monkeypatch: pytest.MonkeyPatch) -> None:
    fb, game = _fake_bot(claim_trader_free=True)
    is_open = MagicMock(return_value=True)
    claim = MagicMock(return_value=True)
    monkeypatch.setattr(trader, "available", lambda g: False)
    monkeypatch.setattr(trader, "is_open", is_open)
    monkeypatch.setattr(trader, "claim_free_on_open_trader", claim)

    fb._trader_free()

    game.refresh.assert_not_called()
    is_open.assert_not_called()
    claim.assert_not_called()
    game.tap.assert_not_called()


def test_trader_free_noop_when_trader_closed(monkeypatch: pytest.MonkeyPatch) -> None:
    fb, game = _fake_bot(claim_trader_free=True)
    claim = MagicMock(return_value=True)
    monkeypatch.setattr(trader, "available", lambda g: True)
    monkeypatch.setattr(trader, "is_open", lambda g: False)
    monkeypatch.setattr(trader, "claim_free_on_open_trader", claim)

    fb._trader_free()

    game.refresh.assert_called_once()
    claim.assert_not_called()
    game.tap.assert_not_called()


def test_trader_free_invokes_claim_only_when_enabled_and_open(monkeypatch: pytest.MonkeyPatch) -> None:
    fb, game = _fake_bot(claim_trader_free=True)
    claim = MagicMock(return_value=True)
    monkeypatch.setattr(trader, "available", lambda g: True)
    monkeypatch.setattr(trader, "is_open", lambda g: True)
    monkeypatch.setattr(trader, "claim_free_on_open_trader", claim)

    fb._trader_free()

    game.refresh.assert_called_once()
    claim.assert_called_once_with(game)
    game.tap.assert_not_called()


def test_trader_free_is_wired_in_extra_names_and_maintain_village(monkeypatch: pytest.MonkeyPatch) -> None:
    assert "_trader_free" in bot_mod.EXTRA_NAMES

    fb, game = _fake_bot(claim_trader_free=False)
    fb.config.bot.remove_obstacles = False
    fb._left_selected = False
    fb._home_fresh = False
    fb._pending = None
    fb._on_status = None
    fb._in_clan = False
    fb.checkpoint = lambda: None
    fb.read_storage_max = lambda: None
    fb.know_village = lambda: None
    fb._obstacles_due = lambda where: False
    fb._clan_visit = lambda: None
    game.uses.return_value = False

    extras_run: list[str] = []
    fb._extra = lambda job: extras_run.append(job.__name__)

    monkeypatch.setattr(bot_mod.village, "leave_battle", lambda g: None)
    monkeypatch.setattr(bot_mod.village, "clear_popups", lambda g: None)
    monkeypatch.setattr(bot_mod.human, "order", lambda rng, items, on: list(items))

    fb.maintain_village()

    assert "_trader_free" in extras_run
    assert extras_run.index("_trader_free") == extras_run.index("_season_pass") + 1


def test_botos_shack_tracked_as_gem_only_and_not_pickable() -> None:
    assert "B.O.T.O's Shack" in gamedata.GEM_ONLY_BUILDINGS
    assert gamedata.BUILDINGS[1000047] == "Master Builder's Hut"
    assert "B.O.T.O's Shack" not in row_names.BUILDER_BUILDINGS
    assert "B.O.T.O's Shack" not in row_names.PICKS["builder_buildings"]
    assert row_names.building("B.O.T.O's Shack", "builder_buildings") == "B.O.T.O's Shack"
    assert row_names.building("B.O.B Control", "builder_buildings") == "B.O.B Control"
    assert row_names.building("O.T.T.O's Outpost", "builder_buildings") == "O.T.T.O's Outpost"
    assert row_names.building("B.O.T.O's Shack", "buildings") == "B.O.T.O's Shack"

    picks_no_hall = upgrade._builder_picks(SimpleNamespace(upgrade_only=[], bob_rush=False, upgrade_hall=False))
    assert picks_no_hall is not None and "B.O.T.O's Shack" not in picks_no_hall


def test_asks_for_gems_fails_closed_when_gem_template_missing() -> None:
    game = MagicMock()
    game.has.side_effect = lambda name: name != T.GEM
    assert build_list.asks_for_gems(game, 600) is True


def test_write_and_read_extras_full_schema_round_trip(tmp_path: Path) -> None:
    instance_dir = tmp_path / "instances" / "1"
    payload = _full_payload()
    assert "updated_at" not in payload

    written = extras.write_extras(instance_dir, payload)

    assert written == instance_dir / "extras.json"
    assert "updated_at" not in payload  # caller dict not mutated
    assert list(instance_dir.glob("*.tmp")) == []

    loaded = extras.read_extras(instance_dir)
    assert loaded is not None
    assert set(extras.SCHEMA_KEYS) <= set(loaded.keys())
    assert set(extras.BUILDER_BASE_KEYS) <= set(loaded["builder_base"].keys())
    datetime.fromisoformat(loaded["updated_at"])
    assert loaded["clan_name"] == "Forged 🛡️ Clan"
    assert loaded["helpers"] == payload["helpers"]
    assert loaded["alerts"] == payload["alerts"]
    assert loaded["magic_items_full"] == payload["magic_items_full"]
    for key, value in payload.items():
        assert loaded[key] == value


def test_write_extras_preserves_explicit_updated_at(tmp_path: Path) -> None:
    stamp = "2026-12-30T14:00:00+00:00"
    payload = {"updated_at": stamp, "source": "manual"}
    extras.write_extras(tmp_path, payload)
    loaded = extras.read_extras(tmp_path)
    assert loaded == payload


def test_write_extras_atomic_failure_preserves_previous_file(tmp_path: Path) -> None:
    extras.write_extras(tmp_path, {"source": "good", "gems": 50})
    with pytest.raises(TypeError):
        extras.write_extras(tmp_path, {"bad": object()})
    assert list(tmp_path.glob("*.tmp")) == []
    loaded = extras.read_extras(tmp_path)
    assert loaded is not None and loaded["source"] == "good" and loaded["gems"] == 50


def test_read_extras_returns_none_for_missing_or_invalid(tmp_path: Path) -> None:
    assert extras.read_extras(tmp_path) is None

    target = tmp_path / "extras.json"
    target.write_text("{broken json", encoding="utf-8")
    assert extras.read_extras(tmp_path) is None

    target.write_text(json.dumps(["not", "an", "object"]), encoding="utf-8")
    assert extras.read_extras(tmp_path) is None

    target.write_bytes(b"\xff\xfe\x00invalid")
    assert extras.read_extras(tmp_path) is None
