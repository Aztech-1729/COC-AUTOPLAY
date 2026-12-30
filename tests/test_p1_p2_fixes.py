"""Unit tests for P1/P2 audit fixes: Shop teal FREE, decor cancel, Trader fast path, Single Player gems."""

from __future__ import annotations

from types import SimpleNamespace
from unittest.mock import MagicMock

import cv2
import numpy as np
import pytest

from farmbot.game import GameNotInFront, T
from farmbot.geometry import Rect
from farmbot.tasks import shop, single_player, trader
from farmbot.vision import Match


def _gem_patch(size: int = 24) -> np.ndarray:
    gem = np.zeros((size, size, 3), dtype=np.uint8)
    pad = max(2, size // 5)
    gem[pad : size - pad, pad : size - pad] = (40, 230, 40)
    inner = max(3, size // 3)
    gem[inner : size - inner, inner : size - inner] = (255, 255, 255)
    return gem


def _hsv_bgr(h: int, s: int, v: int) -> tuple[int, int, int]:
    pixel = np.array([[[h, s, v]]], dtype=np.uint8)
    b, g, r = cv2.cvtColor(pixel, cv2.COLOR_HSV2BGR)[0, 0]
    return int(b), int(g), int(r)


def _shop_screen(btn: Rect, bgr: tuple[int, int, int], w: int = 860, h: int = 672) -> np.ndarray:
    img = np.full((h, w, 3), 45, dtype=np.uint8)
    img[btn.y : btn.y + btn.h, btn.x : btn.x + btn.w] = bgr
    return img


# ---------------------------------------------------------------------------
# Shop FREE: dark-teal event bundle + fail-closed guards + check_in_front + decor cancel
# ---------------------------------------------------------------------------


def test_shop_accepts_dark_teal_free_bundle() -> None:
    # Matches live Merry Clashmas! dark-teal banner HSV (H=95, S=211, V=77).
    teal_bgr = _hsv_bgr(95, 211, 77)
    btn = Rect(235, 586, 153, 45)
    card = Rect(119, 180, 385, 464)
    screen = _shop_screen(btn, teal_bgr)
    lines = [
        (Rect(186, 199, 254, 23), "Merry Clashmas!"),
        (Rect(273, 597, 77, 23), "FREE"),
        (Rect(247, 630, 90, 13), "7d 14h 15m"),
    ]
    gem = _gem_patch()

    assert shop.is_teal_free_backdrop(screen, btn) is True
    assert shop.is_green_pill(screen, btn) is False
    assert shop.is_free_backdrop(screen, btn) is True
    assert shop.verify_free_offer(screen, btn, card, lines, [gem]) is True


def test_shop_rejects_paid_teal_and_paid_blue_bundles() -> None:
    teal_bgr = _hsv_bgr(95, 211, 77)
    blue_paid_bgr = _hsv_bgr(110, 222, 165)  # Live Monthly Deal ($2.09) banner HSV.
    btn = Rect(235, 586, 153, 45)
    card = Rect(119, 180, 385, 464)
    teal_screen = _shop_screen(btn, teal_bgr)
    blue_screen = _shop_screen(btn, blue_paid_bgr)
    gem = _gem_patch()

    # Bright blue paid Monthly Deal banner must be rejected even if OCR says FREE.
    clean_lines = [(Rect(273, 597, 77, 23), "FREE"), (Rect(186, 199, 200, 24), "Monthly Deal")]
    assert shop.is_teal_free_backdrop(blue_screen, btn) is False
    assert shop.verify_free_offer(blue_screen, btn, card, clean_lines, [gem]) is False

    # Dark-teal card with currency / gem / raid medal / external link text must be rejected.
    for bad in ("$0.89", "€1.99", "£4.99", "₹89", "50 Gems", "100 Raid Medals", "Supercell Store"):
        bad_lines = [(Rect(273, 597, 77, 23), "FREE"), (Rect(180, 300, 160, 24), bad)]
        assert shop.verify_free_offer(teal_screen, btn, card, bad_lines, [gem]) is False, bad

    # Dark-teal card with embedded T.GEM icon must be rejected.
    with_gem = teal_screen.copy()
    with_gem[300:324, 240:264] = gem
    assert shop.verify_free_offer(with_gem, btn, card, [(Rect(273, 597, 77, 23), "FREE")], [gem]) is False

    # Non-standalone / trial / discount labels must be rejected.
    for bad_btn in ("FREE TRIAL", "FREEDOM", "50% OFF", "FREE BONUS"):
        bad_btn_lines = [(Rect(273, 597, 100, 23), bad_btn)]
        assert shop.verify_free_offer(teal_screen, btn, card, bad_btn_lines, [gem]) is False, bad_btn

    # Split adjacent OCR box inside button rect saying TRIAL must also be rejected.
    split_lines = [(Rect(260, 597, 50, 23), "FREE"), (Rect(315, 597, 60, 23), "TRIAL")]
    assert shop.verify_free_offer(teal_screen, btn, card, split_lines, [gem]) is False


def test_shop_missing_gem_template_fails_closed() -> None:
    teal_bgr = _hsv_bgr(95, 211, 77)
    btn = Rect(235, 586, 153, 45)
    card = Rect(119, 180, 385, 464)
    screen = _shop_screen(btn, teal_bgr)
    lines = [(Rect(273, 597, 77, 23), "FREE")]
    assert shop.verify_free_offer(screen, btn, card, lines, []) is False

    game = MagicMock()
    game.has.side_effect = lambda name: name == T.CLOSE
    assert shop.claim_free_offers(game) == 0
    game.tap.assert_not_called()


def test_shop_check_in_front_and_decor_cancel(monkeypatch: pytest.MonkeyPatch) -> None:
    teal_bgr = _hsv_bgr(95, 211, 77)
    gem = _gem_patch()
    open_screen = _shop_screen(Rect(235, 586, 153, 45), teal_bgr)
    decor_screen = np.full((672, 860, 3), 60, dtype=np.uint8)
    # Red cancel X just left of green checkmark (matches live 03_shop_after_tap.png geometry).
    decor_screen[277:293, 426:442] = _hsv_bgr(0, 220, 220)
    decor_screen[277:293, 453:469] = _hsv_bgr(60, 220, 220)
    clean_home = np.full((672, 860, 3), 60, dtype=np.uint8)

    state = {"phase": "shop", "front_checks": 0, "taps": []}
    ocr_by_phase = {
        "shop": [(Rect(368, 109, 125, 25), "Offers"), (Rect(273, 597, 77, 23), "FREE")],
        "decor": [(Rect(334, 478, 195, 21), "UNpIaced$IteMs")],
        "home": [],
    }
    screen_by_phase = {"shop": open_screen, "decor": decor_screen, "home": clean_home}

    game = MagicMock()
    game.size = (860, 672)
    game.has.side_effect = lambda name: name in {T.CLOSE, T.GEM, T.BATTLE}
    game.vision.library.get.return_value = [("icons/gem", gem)]
    game._current.side_effect = lambda: screen_by_phase[state["phase"]]
    game.refresh.side_effect = lambda: screen_by_phase[state["phase"]]
    game.find.side_effect = lambda name, *a, **kw: (
        Match(T.CLOSE, 820, 30, 30, 30, 0.99)
        if name == T.CLOSE and state["phase"] == "shop"
        else Match(T.BATTLE, 60, 610, 60, 60, 0.99)
        if name == T.BATTLE and state["phase"] != "shop"
        else None
    )
    game.find_all.side_effect = lambda name, *a, **kw: (
        [Match(T.CLOSE, 820, 30, 30, 30, 0.99)] if name == T.CLOSE and state["phase"] == "shop" else []
    )

    def _check_in_front() -> None:
        state["front_checks"] += 1

    def _tap(x: int, y: int) -> None:
        state["taps"].append((x, y))
        if state["phase"] == "shop" and y > 500:
            state["phase"] = "decor"
        elif state["phase"] == "decor":
            state["phase"] = "home"

    game.check_in_front.side_effect = _check_in_front
    game.tap.side_effect = _tap

    monkeypatch.setattr(shop.wordbuttons, "read", lambda img: ocr_by_phase[state["phase"]])
    monkeypatch.setattr("farmbot.tasks.village.in_chest_room", lambda g: False)
    monkeypatch.setattr("farmbot.tasks.village.clear_popups", lambda g, rounds=3: 0)

    assert shop.claim_free_offers(game) == 1
    assert state["front_checks"] >= 3
    # Last tap must be the red cancel X (~434, 285), never the green checkmark (~461, 285).
    cancel_x, cancel_y = state["taps"][-1]
    assert 426 <= cancel_x <= 442
    assert 277 <= cancel_y <= 293

    # If check_in_front raises GameNotInFront, claim_free_offers must abort before tapping the offer.
    state["phase"] = "shop"
    state["taps"].clear()
    game.check_in_front.side_effect = GameNotInFront("lost focus")
    with pytest.raises(GameNotInFront):
        shop.claim_free_offers(game)
    assert state["taps"] == []


def test_shop_skips_unchanged_offer_without_double_count(monkeypatch: pytest.MonkeyPatch) -> None:
    teal_bgr = _hsv_bgr(95, 211, 77)
    gem = _gem_patch()
    screen = _shop_screen(Rect(235, 586, 153, 45), teal_bgr)
    lines = [(Rect(368, 109, 125, 25), "Offers"), (Rect(273, 597, 77, 23), "FREE")]
    tapped: list[tuple[int, int]] = []
    still_open = {"value": True}

    game = MagicMock()
    game.size = (860, 672)
    game.has.side_effect = lambda name: name in {T.CLOSE, T.GEM, T.BATTLE}
    game.vision.library.get.return_value = [("icons/gem", gem)]
    game._current.return_value = screen
    game.refresh.return_value = screen
    game.find.side_effect = lambda name, *a, **kw: (
        Match(T.CLOSE, 820, 30, 30, 30, 0.99) if name == T.CLOSE and still_open["value"] else None
    )
    game.find_all.side_effect = lambda name, *a, **kw: (
        [Match(T.CLOSE, 820, 30, 30, 30, 0.99)] if name == T.CLOSE and still_open["value"] else []
    )
    game.tap.side_effect = lambda x, y: tapped.append((x, y))
    game.tap_match.side_effect = lambda m: still_open.__setitem__("value", False)

    monkeypatch.setattr(shop.wordbuttons, "read", lambda img: lines)
    monkeypatch.setattr("farmbot.tasks.village.in_chest_room", lambda g: False)
    monkeypatch.setattr("farmbot.tasks.village.clear_popups", lambda g, rounds=3: 0)

    assert shop.claim_free_offers(game) == 0
    # Only the offers header (if any) and one attempt on the FREE button — never MAX_CLAIMS loops.
    free_taps = [xy for xy in tapped if xy[1] > 500]
    assert len(free_taps) == 1


# ---------------------------------------------------------------------------
# Trader FREE: direct-to-Sold Out!, Buy Deal? modal, Buy Deal? gem refusal, miss
# ---------------------------------------------------------------------------


def _trader_game(
    *,
    after_tap_buy_deal: bool,
    gem_in_modal: bool,
    after_tap_green: bool,
    include_gem_template: bool = True,
    after_tap_free_still_present: bool = True,
) -> tuple[MagicMock, list[str], dict]:
    green_screen = np.full((672, 860, 3), _hsv_bgr(55, 220, 220), dtype=np.uint8)
    beige_screen = np.full((672, 860, 3), (200, 215, 225), dtype=np.uint8)
    title = Match(T.TRADER_TITLE, 430, 84, 220, 40, 0.95)
    deal = Match(T.TRADER_FREE, 308, 337, 50, 14, 0.95)
    buy_title = Match(T.BUY_DEAL_TITLE, 430, 220, 180, 40, 0.95)
    modal_free = Match(T.TRADER_FREE, 430, 400, 80, 24, 0.95)
    modal_gem = Match(T.GEM, 460, 400, 28, 28, 0.95)
    outer_x = Match(T.CLOSE, 810, 90, 36, 36, 0.95)
    inner_x = Match(T.CLOSE, 630, 220, 36, 36, 0.95)

    state = {"phase": "open", "buy_open": False, "screen": green_screen}
    tapped: list[str] = []

    names = {T.TRADER_TITLE, T.TRADER_FREE, T.BUY_DEAL_TITLE, T.CLOSE}
    if include_gem_template:
        names.add(T.GEM)

    game = MagicMock()
    game.size = (860, 672)
    game.region.side_effect = lambda r: r if isinstance(r, Rect) else Rect(*r)
    game.has.side_effect = lambda name: name in names
    game.refresh.side_effect = lambda: state["screen"]
    Object_screen = property(lambda self: state["screen"])
    type(game).screen = Object_screen

    def _find(name: str, threshold=None, region=None):
        if name == T.TRADER_TITLE and state["phase"] in ("open", "claimed"):
            return title
        if name == T.BUY_DEAL_TITLE and state["buy_open"]:
            return buy_title
        if name == T.GEM and state["buy_open"] and gem_in_modal:
            return modal_gem
        if name == T.TRADER_FREE and state["buy_open"]:
            return modal_free
        return None

    def _find_all(name: str, threshold=None, region=None):
        if name == T.TRADER_FREE:
            if state["phase"] == "open":
                return [deal]
            if state["phase"] == "claimed" and after_tap_free_still_present:
                return [deal]
            return []
        if name == T.CLOSE:
            if state["buy_open"]:
                return [outer_x, inner_x]
            if state["phase"] in ("open", "claimed"):
                return [outer_x]
        return []

    def _tap_match(m: Match):
        tapped.append(f"{m.name}@{m.x},{m.y}")
        if m == deal:
            state["phase"] = "claimed"
            state["buy_open"] = after_tap_buy_deal
            state["screen"] = green_screen if after_tap_green else beige_screen
        elif m == modal_free:
            state["buy_open"] = False
            state["screen"] = beige_screen
        elif m == inner_x:
            state["buy_open"] = False
        elif m == outer_x:
            state["phase"] = "closed"

    game.find.side_effect = _find
    game.find_all.side_effect = _find_all
    game.tap_match.side_effect = _tap_match
    return game, tapped, state


def test_trader_direct_to_sold_out_fast_path_returns_true_and_closes() -> None:
    game, tapped, state = _trader_game(
        after_tap_buy_deal=False,
        gem_in_modal=False,
        after_tap_green=False,
        after_tap_free_still_present=True,  # Live 14_trader_confirm_modal.png still shows FREE below Sold Out!
    )
    assert trader.claim_free_on_open_trader(game) is True
    assert state["phase"] == "closed"
    assert tapped == [f"{T.TRADER_FREE}@308,337", f"{T.CLOSE}@810,90"]


def test_trader_no_modal_and_still_green_returns_false_and_closes(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(trader.wordbuttons, "read", lambda img: [])
    game, tapped, state = _trader_game(
        after_tap_buy_deal=False,
        gem_in_modal=False,
        after_tap_green=True,
        after_tap_free_still_present=True,
    )
    assert trader.claim_free_on_open_trader(game) is False
    assert state["phase"] == "closed"
    assert tapped == [f"{T.TRADER_FREE}@308,337", f"{T.CLOSE}@810,90"]


def test_trader_buy_deal_free_modal_claims_and_closes() -> None:
    game, tapped, state = _trader_game(
        after_tap_buy_deal=True,
        gem_in_modal=False,
        after_tap_green=False,
    )
    assert trader.claim_free_on_open_trader(game) is True
    assert state["phase"] == "closed"
    assert tapped == [
        f"{T.TRADER_FREE}@308,337",
        f"{T.TRADER_FREE}@430,400",
        f"{T.CLOSE}@810,90",
    ]


def test_trader_buy_deal_gem_modal_refuses_and_closes_both() -> None:
    game, tapped, state = _trader_game(
        after_tap_buy_deal=True,
        gem_in_modal=True,
        after_tap_green=False,
    )
    assert trader.claim_free_on_open_trader(game) is False
    assert state["phase"] == "closed"
    assert f"{T.TRADER_FREE}@430,400" not in tapped
    assert tapped == [
        f"{T.TRADER_FREE}@308,337",
        f"{T.CLOSE}@630,220",
        f"{T.CLOSE}@810,90",
    ]


def test_trader_available_fails_closed_without_gem() -> None:
    game, tapped, _ = _trader_game(
        after_tap_buy_deal=False,
        gem_in_modal=False,
        after_tap_green=False,
        include_gem_template=False,
    )
    assert trader.available(game) is False
    assert trader.claim_free_on_open_trader(game) is False
    assert tapped == []


# ---------------------------------------------------------------------------
# Single Player: multi-scale gem check
# ---------------------------------------------------------------------------


def test_single_player_detects_scaled_gem_on_small_button() -> None:
    btn = Rect(500, 400, 100, 30)  # patch height = 50 (< 80px raw gem template)
    screen = np.full((672, 860, 3), 40, dtype=np.uint8)
    screen[390:440, 480:620] = (30, 200, 50)
    raw_gem = _gem_patch(size=80)
    small_gem = cv2.resize(raw_gem, None, fx=0.45, fy=0.45)  # 36x36 fits inside 50px patch
    screen[397 : 397 + small_gem.shape[0], 505 : 505 + small_gem.shape[1]] = small_gem

    game = SimpleNamespace(
        has=lambda n: n == T.GEM,
        _current=lambda: screen,
        vision=SimpleNamespace(library=SimpleNamespace(get=lambda n: [(1.0, raw_gem)])),
    )
    assert single_player._find_attack_button(game, [(btn, "Attack")]) is None
