"""Trader Weekly Deals — strictly FREE-only helper (never spends Gems or Raid Medals).

Safety invariants:
- Only interacts when the ``Weekly Deals`` window header (``trader/title``) is visible.
- Only targets a ``FREE`` slot matching ``trader/free_label`` inside the left-upper
  card grid whose surrounding card pixels are predominantly bright green.
- On the ``Buy Deal?`` confirmation dialog, verifies NO gem icon is present AND
  ``trader/free_label`` is visible inside the button region; otherwise closes via ``X``.
- Always leaves the village with no Trader dialog open.
"""

from __future__ import annotations

import logging
from typing import TYPE_CHECKING

import cv2
import numpy as np

from farmbot.game import Game, T
from farmbot.geometry import Rect

if TYPE_CHECKING:
    from farmbot.vision import Match

log = logging.getLogger(__name__)

TITLE_LIKENESS = 0.85
FREE_LIKENESS = 0.85
CLOSE_LIKENESS = 0.80
# Bright neon-green glow of Trader's weekly FREE card (excludes beige/purple paid cards).
FREE_GREEN_LOW = (35, 110, 140)
FREE_GREEN_HIGH = (75, 255, 255)
MIN_GREEN_SHARE = 0.35

SETTLE_WAIT = 0.9
# Weekly Deals card grid (excludes left tab rail and bottom bar).
DEALS_GRID = Rect(300, 195, 815, 595)


def available(game: Game) -> bool:
    """True when all Trader FREE-only template assets are loaded."""
    return all(game.has(name) for name in (T.TRADER_TITLE, T.TRADER_FREE, T.BUY_DEAL_TITLE, T.CLOSE))


def is_open(game: Game) -> bool:
    """True when the Trader's ``Weekly Deals`` modal header is visible."""
    return bool(game.has(T.TRADER_TITLE) and game.find(T.TRADER_TITLE, TITLE_LIKENESS) is not None)


def _card_is_green(screen: np.ndarray, free_match: Match) -> bool:
    """Verify the card surrounding ``free_match`` has the bright green FREE backdrop."""
    if screen is None or screen.size == 0:
        return False
    h, w = screen.shape[:2]
    x0 = max(free_match.x - 90, 0)
    x1 = min(free_match.x + 90, w)
    y0 = max(free_match.y - 220, 0)
    y1 = min(free_match.y - 40, h)
    if x1 <= x0 or y1 <= y0:
        return False
    hsv = cv2.cvtColor(screen[y0:y1, x0:x1], cv2.COLOR_BGR2HSV)
    green = cv2.inRange(hsv, np.array(FREE_GREEN_LOW, np.uint8), np.array(FREE_GREEN_HIGH, np.uint8))
    return float((green > 0).mean()) >= MIN_GREEN_SHARE


def find_free_deal(game: Game) -> Match | None:
    """Find a strictly FREE green deal card on the open ``Weekly Deals`` grid."""
    if not is_open(game) or not game.has(T.TRADER_FREE):
        return None
    region = game.region(DEALS_GRID)
    for hit in game.find_all(T.TRADER_FREE, FREE_LIKENESS, region=region):
        if _card_is_green(game.screen, hit):
            return hit
    return None


def confirm_is_free(game: Game) -> Match | None:
    """On a ``Buy Deal?`` modal, return the ``FREE`` button match ONLY if safe.

    Returns ``None`` if a Gem icon is visible anywhere inside the modal button
    zone or if ``trader/free_label`` does not match.
    """
    if not game.has(T.BUY_DEAL_TITLE):
        return None
    title = game.find(T.BUY_DEAL_TITLE, TITLE_LIKENESS)
    if title is None:
        return None
    btn_region = game.region(Rect(max(title.x - 260, 0), title.y + 80, 520, 260))
    if game.has(T.GEM) and game.find(T.GEM, region=btn_region) is not None:
        log.warning("Trader: Buy Deal? shows a gem icon — refusing to confirm")
        return None
    if not game.has(T.TRADER_FREE):
        return None
    return game.find(T.TRADER_FREE, FREE_LIKENESS, region=btn_region)


def close(game: Game) -> None:
    """Close ``Buy Deal?`` and/or ``Weekly Deals`` via red ``X`` buttons only."""
    for _ in range(3):
        game.refresh()
        has_buy = game.has(T.BUY_DEAL_TITLE) and game.find(T.BUY_DEAL_TITLE, TITLE_LIKENESS) is not None
        if not has_buy and not is_open(game):
            return
        closes = game.find_all(T.CLOSE, CLOSE_LIKENESS) if game.has(T.CLOSE) else []
        if not closes:
            return
        # Inner modal X sits lower/further left than the outer Weekly Deals X.
        target = max(closes, key=lambda m: m.y) if has_buy else max(closes, key=lambda m: (m.x, -m.y))
        game.tap_match(target)
        game.wait(SETTLE_WAIT)


def claim_free_on_open_trader(game: Game) -> bool:
    """Claim the free weekly item when ``Weekly Deals`` is already open.

    Strictly verifies green FREE card AND zero-gem FREE confirmation modal;
    always closes the Trader window before returning.
    """
    if not available(game) or not is_open(game):
        return False
    try:
        deal = find_free_deal(game)
        if deal is None:
            return False
        log.info("Trader: tapping FREE weekly deal at (%d, %d)", deal.x, deal.y)
        game.tap_match(deal)
        game.wait(SETTLE_WAIT)
        game.refresh()
        free_btn = confirm_is_free(game)
        if free_btn is None:
            log.info("Trader: confirmation dialog wasn't verified strictly FREE; cancelling")
            return False
        game.tap_match(free_btn)
        game.wait(SETTLE_WAIT)
        return True
    finally:
        close(game)
