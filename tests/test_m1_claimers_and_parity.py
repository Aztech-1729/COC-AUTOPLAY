"""Unit tests for M1 claimers, warnings, zero-gem fail-closed guards, and v1.17 parity helpers."""

from __future__ import annotations

from datetime import UTC, datetime, timedelta
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import MagicMock

import numpy as np

from farmbot import accounts, extras, winocr
from farmbot.config import Config
from farmbot.game import T
from farmbot.geometry import Rect
from farmbot.tasks import attack, build_list, clan_games, cookbook, export, shop, single_player, trader


def _green_screen(w: int = 860, h: int = 672, rect: Rect | None = None) -> np.ndarray:
    img = np.full((h, w, 3), 40, dtype=np.uint8)
    if rect is not None:
        img[rect.y : rect.y + rect.h, rect.x : rect.x + rect.w] = (30, 200, 50)
    return img


def _gem_patch() -> np.ndarray:
    gem = np.zeros((20, 20, 3), dtype=np.uint8)
    gem[4:16, 4:16] = (40, 230, 40)
    gem[7:13, 7:13] = (255, 255, 255)
    return gem


# ---------------------------------------------------------------------------
# Shop FREE
# ---------------------------------------------------------------------------


def test_shop_currency_and_external_link_guards() -> None:
    for bad in ("$0.00", "€1.99", "£4.99", "₹89", "¥120", "USD 5", "INR 100", "Buy", "Purchase", "80 Gems", "Raid Medals", "0.99"):
        assert shop.has_currency_token(bad), bad
    for ok in ("FREE", "Merry Clashmas!", "10x Glowy Ore", "5d 18h"):
        assert not shop.has_currency_token(ok), ok
    assert shop.is_external_link("Visit Supercell Store")
    assert shop.is_external_link("Creator Boost Code")
    assert not shop.is_external_link("FREE Bundle")


def test_shop_verify_free_offer_dual_gate_and_fail_closed() -> None:
    btn = Rect(100, 300, 120, 48)
    card = Rect(60, 120, 200, 240)
    gem = _gem_patch()
    screen = _green_screen(rect=btn)
    lines = [(Rect(120, 312, 80, 24), "FREE"), (Rect(80, 150, 160, 24), "Merry Clashmas!")]

    assert shop.verify_free_offer(screen, btn, card, lines, [gem])
    # Fail closed when gem template list is empty
    assert not shop.verify_free_offer(screen, btn, card, lines, [])
    # Reject currency / gem / raid medal text
    for bad_txt in ("$0.99", "50 Gems", "100 Raid Medals", "Supercell Store"):
        assert not shop.verify_free_offer(screen, btn, card, [(Rect(120, 312, 80, 24), "FREE"), (Rect(80, 150, 160, 24), bad_txt)], [gem])
    # Reject non-green button backdrop
    gray = _green_screen()
    assert not shop.verify_free_offer(gray, btn, card, lines, [gem])
    # Reject embedded T.GEM icon inside card
    with_gem = screen.copy()
    with_gem[180:200, 120:140] = gem
    assert not shop.verify_free_offer(with_gem, btn, card, lines, [gem])


def test_shop_claim_free_refuses_without_gem_template() -> None:
    game = MagicMock()
    game.has.side_effect = lambda name: name == T.CLOSE
    assert shop.claim_free_offers(game) == 0
    game.tap.assert_not_called()


# ---------------------------------------------------------------------------
# Trader FREE
# ---------------------------------------------------------------------------


def test_trader_fails_closed_without_gem_template() -> None:
    game = MagicMock()
    game.has.side_effect = lambda name: name in {T.TRADER_TITLE, T.TRADER_FREE, T.BUY_DEAL_TITLE, T.CLOSE}
    assert not trader.available(game)
    game.find.side_effect = lambda name, *a, **kw: SimpleNamespace(x=400, y=200) if name == T.BUY_DEAL_TITLE else None
    assert trader.confirm_is_free(game) is None


# ---------------------------------------------------------------------------
# Single Player
# ---------------------------------------------------------------------------


def test_single_player_parse_and_fail_closed_attack_button() -> None:
    lines = [
        (Rect(100, 40, 100, 30), "42 / 90"),
        (Rect(300, 250, 120, 30), "150,000"),
        (Rect(300, 290, 120, 30), "150,000"),
    ]
    parsed = single_player.parse_campaign_lines(lines, (860, 672))
    assert parsed["stars_earned"] == 42
    assert parsed["stars_total"] == 90
    assert parsed["loot_available"] == 300_000

    btn = Rect(500, 400, 140, 50)
    screen = _green_screen(rect=btn)
    gem = _gem_patch()
    no_gem_game = SimpleNamespace(has=lambda n: False, _current=lambda: screen, vision=SimpleNamespace(library=SimpleNamespace(get=lambda n: [])))
    assert single_player._find_attack_button(no_gem_game, [(btn, "Attack")]) is None

    ok_game = SimpleNamespace(has=lambda n: n == T.GEM, _current=lambda: screen, vision=SimpleNamespace(library=SimpleNamespace(get=lambda n: [(1.0, gem)])))
    assert single_player._find_attack_button(ok_game, [(btn, "Attack")]) == btn

    with_gem = screen.copy()
    with_gem[410:430, 550:570] = gem
    gem_game = SimpleNamespace(has=lambda n: n == T.GEM, _current=lambda: with_gem, vision=SimpleNamespace(library=SimpleNamespace(get=lambda n: [(1.0, gem)])))
    assert single_player._find_attack_button(gem_game, [(btn, "Attack")]) is None


def test_bot_single_player_is_opt_in(tmp_path: Path, monkeypatch) -> None:
    from farmbot.bot import Bot

    cfg = Config()
    cfg.bot.play_single_player = False
    cfg.home = tmp_path
    bot = Bot.__new__(Bot)
    bot.config = cfg
    bot.game = MagicMock()
    bot._account = None
    bot._village_path = lambda name: tmp_path / "village.json"
    bot._now = lambda: datetime(2026, 12, 30, 12, 0, tzinfo=UTC)
    bot._single_player_after = None
    scan = MagicMock()
    monkeypatch.setattr(single_player, "scan_or_attack", scan)

    bot._single_player()
    scan.assert_not_called()


# ---------------------------------------------------------------------------
# Cookbook
# ---------------------------------------------------------------------------


def test_cookbook_match_fail_closed_and_size_unpack(monkeypatch) -> None:
    lines = [(Rect(100, 120, 160, 24), "Super Dragons"), (Rect(100, 240, 160, 24), "Army 2")]
    assert cookbook.find_cookbook_name(lines, "Super Dragons") == lines[0][0]
    assert cookbook.find_cookbook_name(lines, "Army 1") is None

    no_gem_game = SimpleNamespace(has=lambda n: False, vision=SimpleNamespace(library=SimpleNamespace(get=lambda n: [])))
    assert cookbook._has_gems(no_gem_game, 100, 500) is True

    captured_bounds: list[tuple[int, int]] = []
    monkeypatch.setattr(cookbook.recipes, "_read", lambda g: [(Rect(300, 300, 200, 30), "Replace army?")])
    monkeypatch.setattr(cookbook, "_has_gems", lambda g, top, bottom: (captured_bounds.append((top, bottom)), True)[1])
    fake = SimpleNamespace(
        size=(1200, 600),
        wait=lambda *a, **kw: None,
        has=lambda n: n == T.CLOSE,
        click=MagicMock(return_value=True),
    )
    assert cookbook._confirm_zero_gem(fake) is False
    # Must unpack (w, h) as (_, h) so bottom is 0.85 * 600 = 510, NOT 0.85 * 1200 = 1020.
    assert captured_bounds == [(int(600 * 0.2), int(600 * 0.85))]
    fake.click.assert_called_once_with(T.CLOSE)


# ---------------------------------------------------------------------------
# 1-Gem Goblin, Snow: ON, Extras, Accounts, WinOCR, Clan Games, Attack
# ---------------------------------------------------------------------------


def test_goblin_status_and_bot_alert(tmp_path: Path, monkeypatch) -> None:
    from farmbot.bot import Bot

    assert build_list.goblins(SimpleNamespace()) == set()
    assert build_list.goblin_status(SimpleNamespace()) == set()

    cfg = Config()
    cfg.home = tmp_path
    bot = Bot.__new__(Bot)
    bot.config = cfg
    bot.game = SimpleNamespace()
    bot._account = None
    bot._village_path = lambda name: tmp_path / "village.json"
    t0 = datetime(2026, 12, 30, 12, 0, tzinfo=UTC)
    bot._now = lambda: t0
    bot._goblin_warned_at = None

    monkeypatch.setattr(build_list, "goblin_status", lambda g: {"builder"})
    bot._check_goblin_worker()
    data = extras.read_extras(tmp_path)
    assert data is not None and any(a["title"] == "Goblin Worker available" for a in data["alerts"])
    assert bot._goblin_warned_at == t0

    bot._now = lambda: t0 + timedelta(minutes=10)
    monkeypatch.setattr(build_list, "goblin_status", lambda g: set())
    bot._check_goblin_worker()
    data = extras.read_extras(tmp_path)
    assert data is not None and not any(a["title"] == "Goblin Worker available" for a in data["alerts"])


def test_export_snow_and_tag_helpers() -> None:
    assert export.detect_snow_in_lines([(Rect(10, 100, 120, 24), "Snow ON")]) is True
    assert export.detect_snow_in_lines([(Rect(10, 100, 120, 24), "Snowfall OFF")]) is False
    assert export.detect_snow_in_lines([(Rect(50, 100, 80, 24), "Snow"), (Rect(400, 100, 50, 24), "ON")]) is True
    assert export.detect_snow_in_lines([(Rect(50, 100, 80, 24), "Music"), (Rect(400, 100, 50, 24), "ON")]) is None
    assert export.extract_player_tag([(Rect(10, 10, 120, 24), "Tag #abc12345")]) == "#ABC12345"


def test_extras_upsert_and_clear_preserve_fields(tmp_path: Path) -> None:
    extras.write_extras(tmp_path, {"gems": 1234, "raid_medals": 567, "alerts": [{"severity": "info", "title": "Other", "detail": "keep"}]})
    extras.upsert_alert(tmp_path, "warn", "Snow: ON in Settings", "Turn OFF")
    extras.upsert_alert(tmp_path, "warn", "  snow: on in settings ", "Updated")
    data = extras.read_extras(tmp_path)
    assert data is not None
    assert data["gems"] == 1234 and data["raid_medals"] == 567
    assert len(data["alerts"]) == 2
    assert any(a["title"] == "Other" for a in data["alerts"])
    assert extras.clear_alert(tmp_path, "SNOW: ON IN SETTINGS") is True
    assert extras.clear_alert(tmp_path, "missing") is False
    data2 = extras.read_extras(tmp_path)
    assert data2 is not None and [a["title"] for a in data2["alerts"]] == ["Other"]


def test_accounts_bogus_names_and_normalize_tag() -> None:
    assert accounts.is_bogus_name("TRY AGAIN")
    assert accounts.is_bogus_name("Connection Lost!")
    assert not accounts.is_bogus_name("ValidPlayer")
    assert accounts.normalize_tag(" #abc12345 ") == "#ABC12345"
    assert accounts.normalize_tag("bad") == ""


def test_winocr_empty_image_and_api() -> None:
    assert callable(winocr.available)
    assert winocr.recognize_lines(np.empty((0, 0, 3), dtype=np.uint8)) is None
    assert callable(winocr.recognize_text)
    assert callable(winocr.recognize_lines_tsv)
    assert callable(winocr.close)


def test_clan_games_wall_and_builder_troop_guards() -> None:
    assert clan_games.is_wall_challenge("Wall Whacker", "Destroy 50 Walls")
    assert not clan_games.has_wall_breakers({"barbarian": True})
    assert clan_games.has_wall_breakers({"super_wall_breaker": True})
    assert clan_games.classify("Bomber Rampage", "Destroy buildings with Bombers", builder_card=True) is None
    assert clan_games.classify("Building Boom", "Destroy 50 buildings in Versus", builder_card=True) == "builder"


def test_deploy_points_single_lead_shifts_one_side_at_a_time() -> None:
    pts = attack.DeployPoints(
        {"nw": [(10, 10)], "ne": [(20, 20)], "sw": [(30, 30)]},
        ["nw"],
        spare=("ne", "sw"),
    )
    pts.single_lead = True
    assert pts.live == ["nw"]
    assert pts.reserve == ["ne", "sw"]
    assert pts.refused("nw") is True
    assert pts.live == ["nw", "ne"]
    assert pts.reserve == ["sw"]
    pts.landed("ne")
    assert pts.live == ["ne"]
    assert "nw" in pts.reserve
