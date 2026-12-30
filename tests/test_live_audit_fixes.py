"""Tests for bugs found during the live Clash of Clans button-by-button audit."""

from __future__ import annotations

from pathlib import Path
from unittest.mock import MagicMock

import numpy as np

from farmbot import screens
from farmbot.game import T
from farmbot.geometry import Rect
from farmbot.tasks import trader, village
from farmbot.vision import Match, TemplateLibrary


def _mock_game(visible: dict[str, Match | list[Match] | None], screen: np.ndarray | None = None) -> MagicMock:
    game = MagicMock()
    game.screen = screen if screen is not None else np.zeros((920, 1177, 3), dtype=np.uint8)
    game.size = (game.screen.shape[1], game.screen.shape[0])
    game.clock.return_value = 0.0
    game.region.side_effect = lambda r: r if isinstance(r, Rect) else Rect(*r)
    game.has.side_effect = lambda name: name in visible
    game.tapped: list[str] = []

    def _find(name: str, threshold=None, region=None):
        val = visible.get(name)
        if isinstance(val, list):
            return val[0] if val else None
        return val

    def _find_all(name: str, threshold=None, region=None):
        val = visible.get(name)
        if isinstance(val, list):
            return val
        return [val] if val is not None else []

    def _click(name: str, threshold=None, region=None):
        m = _find(name, threshold, region)
        if m is None:
            return False
        game.tapped.append(name)
        visible.clear()
        return True

    def _tap_match(match: Match):
        game.tapped.append(f"match@{match.x},{match.y}")
        visible.clear()

    game.find.side_effect = _find
    game.find_all.side_effect = _find_all
    game.click.side_effect = _click
    game.tap_match.side_effect = _tap_match
    return game


def test_confirm_exit_taps_cancel_never_okay() -> None:
    """Critical safety test: Confirm Exit must never click Okay (which quits CoC)."""
    title = Match(T.CONFIRM_EXIT_TITLE, 588, 315, 305, 54, 0.99)
    cancel = Match(T.CONFIRM_EXIT_CANCEL, 442, 566, 225, 92, 0.99)
    okay = Match(T.OKAY, 731, 567, 108, 40, 1.00)
    game = _mock_game({
        T.CONFIRM_EXIT_TITLE: title,
        T.CONFIRM_EXIT_CANCEL: cancel,
        T.OKAY: okay,
    })

    assert screens.identify(game, refresh=False) is screens.Screen.POPUP
    assert village.clear_popups(game, rounds=1) == 1
    assert game.tapped == [T.CONFIRM_EXIT_CANCEL]


def test_confirm_exit_without_cancel_refuses_okay() -> None:
    title = Match(T.CONFIRM_EXIT_TITLE, 588, 315, 305, 54, 0.99)
    okay = Match(T.OKAY, 731, 567, 108, 40, 1.00)
    game = _mock_game({T.CONFIRM_EXIT_TITLE: title, T.OKAY: okay})

    assert village.clear_popups(game, rounds=1) == 1
    assert T.OKAY not in game.tapped


def test_buy_deal_closes_via_x_never_confirms() -> None:
    title = Match(T.BUY_DEAL_TITLE, 597, 315, 215, 54, 0.99)
    inner_x = Match(T.CLOSE, 855, 316, 44, 46, 0.98)
    outer_x = Match(T.CLOSE, 1106, 149, 44, 46, 0.90)
    confirm = Match(T.CONFIRM, 588, 560, 120, 45, 0.99)
    game = _mock_game({
        T.BUY_DEAL_TITLE: title,
        T.CLOSE: [outer_x, inner_x],
        T.CONFIRM: confirm,
    })

    assert screens.identify(game, refresh=False) is screens.Screen.POPUP
    assert village.clear_popups(game, rounds=1) == 1
    assert game.tapped == ["match@855,316"]


def test_trader_refuses_gem_confirmation() -> None:
    title = Match(T.BUY_DEAL_TITLE, 597, 315, 215, 54, 0.99)
    gem = Match(T.GEM, 620, 560, 32, 32, 0.95)
    free = Match(T.TRADER_FREE, 588, 560, 122, 38, 0.95)
    game = _mock_game({T.BUY_DEAL_TITLE: title, T.GEM: gem, T.TRADER_FREE: free})

    assert trader.confirm_is_free(game) is None


def test_trader_allows_strictly_free_without_gem() -> None:
    title = Match(T.BUY_DEAL_TITLE, 597, 315, 215, 54, 0.99)
    free = Match(T.TRADER_FREE, 588, 560, 122, 38, 0.95)
    game = _mock_game({T.BUY_DEAL_TITLE: title, T.TRADER_FREE: free, T.GEM: None})

    assert trader.confirm_is_free(game) == free


def test_trader_requires_green_card_backdrop() -> None:
    # Beige paid card (saturation ~20) must be rejected even if FREE label matched.
    screen = np.full((920, 1177, 3), (200, 215, 225), dtype=np.uint8)
    free = Match(T.TRADER_FREE, 443, 466, 122, 38, 0.98)
    assert trader._card_is_green(screen, free) is False

    # Bright green Trader FREE card (BGR for neon green) must pass.
    green_screen = np.full((920, 1177, 3), (40, 220, 110), dtype=np.uint8)
    assert trader._card_is_green(green_screen, free) is True


def test_new_audit_templates_are_present() -> None:
    lib = TemplateLibrary(Path("templates"))
    for name in (
        T.CONFIRM_EXIT_TITLE,
        T.CONFIRM_EXIT_CANCEL,
        T.BUY_DEAL_TITLE,
        T.TRADER_TITLE,
        T.TRADER_FREE,
    ):
        assert lib.has(name), f"missing template {name}"
    close_names = {p[0] for p in lib.get(T.CLOSE)}
    assert "buttons/close/events" in close_names
    assert "buttons/close/magic" in close_names
    assert "buttons/close/shop" in close_names
