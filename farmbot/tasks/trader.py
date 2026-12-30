"""Trader Weekly Deals — strictly FREE-only helper (never spends Gems or Raid Medals).

Safety invariants:
- Only interacts when the ``Weekly Deals`` window header (``trader/title``) is visible.
- Only targets a ``FREE`` slot matching ``trader/free_label`` inside the left-upper
  card grid whose surrounding card pixels are predominantly bright green.
- If a ``Buy Deal?`` confirmation dialog appears, verifies NO gem icon is present AND
  ``trader/free_label`` is visible inside the button region; otherwise closes via ``X``.
- If no ``Buy Deal?`` modal appears (current CoC client claims FREE deals directly to
  ``Sold Out!``), confirms ``Weekly Deals`` is still open and the tapped green ``FREE``
  card is now gone / no longer green / shows ``Sold Out!``.
- Always leaves the village with no Trader dialog open.
"""

from __future__ import annotations

import logging
import re
from datetime import timedelta
from typing import TYPE_CHECKING

import cv2
import numpy as np

from farmbot import wordbuttons
from farmbot.game import Game, T
from farmbot.geometry import Rect

if TYPE_CHECKING:
    from farmbot.vision import Match

log = logging.getLogger(__name__)

LOOK_EVERY = timedelta(hours=4)

TITLE_LIKENESS = 0.85
FREE_LIKENESS = 0.85
CLOSE_LIKENESS = 0.80
# Bright neon-green glow of Trader's weekly FREE card (excludes beige/purple paid cards).
FREE_GREEN_LOW = (35, 110, 140)
FREE_GREEN_HIGH = (75, 255, 255)
MIN_GREEN_SHARE = 0.35

SETTLE_WAIT = 0.9
SAME_SLOT_RADIUS = 45
SOLD_OUT_RE = re.compile(r"\bsold\s*out\b", re.IGNORECASE)
# Weekly Deals card grid (excludes left tab rail and bottom bar).
DEALS_GRID = Rect(300, 195, 815, 595)


def available(game: Game) -> bool:
    """True when all Trader FREE-only template assets (including ``T.GEM``) are loaded."""
    return all(game.has(name) for name in (T.TRADER_TITLE, T.TRADER_FREE, T.BUY_DEAL_TITLE, T.CLOSE, T.GEM))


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
    if not game.has(T.GEM):
        log.warning("Trader: missing icons/gem template; refusing to confirm")
        return None
    if game.find(T.GEM, region=btn_region) is not None:
        log.warning("Trader: Buy Deal? shows a gem icon — refusing to confirm")
        return None
    if not game.has(T.TRADER_FREE):
        return None
    return game.find(T.TRADER_FREE, FREE_LIKENESS, region=btn_region)


def _buy_deal_open(game: Game) -> bool:
    return bool(game.has(T.BUY_DEAL_TITLE) and game.find(T.BUY_DEAL_TITLE, TITLE_LIKENESS) is not None)


def _same_slot(a: Match, b: Match, radius: int = SAME_SLOT_RADIUS) -> bool:
    return abs(a.x - b.x) <= radius and abs(a.y - b.y) <= radius


def _has_sold_out_near(screen: np.ndarray, deal: Match) -> bool:
    if screen is None or screen.size == 0:
        return False
    h, w = screen.shape[:2]
    x0 = max(deal.x - 110, 0)
    x1 = min(deal.x + 110, w)
    y0 = max(deal.y - 220, 0)
    y1 = min(deal.y + 40, h)
    if x1 <= x0 or y1 <= y0:
        return False
    try:
        lines = wordbuttons.read(screen[y0:y1, x0:x1])
    except Exception:
        return False
    return any(SOLD_OUT_RE.search(text) for _, text in lines)


def _deal_is_claimed(game: Game, deal: Match) -> bool:
    """True when ``Weekly Deals`` is open and the tapped green ``FREE`` card turned claimed/Sold Out."""
    if not is_open(game):
        return False
    hits = (
        game.find_all(T.TRADER_FREE, FREE_LIKENESS, region=game.region(DEALS_GRID))
        if game.has(T.TRADER_FREE)
        else []
    )
    if any(_same_slot(hit, deal) and _card_is_green(game.screen, hit) for hit in hits):
        return False
    return not _card_is_green(game.screen, deal) or _has_sold_out_near(game.screen, deal)


def close(game: Game) -> None:
    """Close ``Buy Deal?`` and/or ``Weekly Deals`` via red ``X`` buttons only."""
    for _ in range(3):
        game.refresh()
        has_buy = _buy_deal_open(game)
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

    Strictly verifies green FREE card and handles both the ``Buy Deal?`` zero-gem
    confirmation modal and the direct-to-``Sold Out!`` fast path on current CoC;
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
        if _buy_deal_open(game):
            free_btn = confirm_is_free(game)
            if free_btn is None:
                log.info("Trader: confirmation dialog wasn't verified strictly FREE; cancelling")
                return False
            game.tap_match(free_btn)
            game.wait(SETTLE_WAIT)
            return True
        if _deal_is_claimed(game, deal):
            log.info("Trader: FREE weekly deal at (%d, %d) claimed directly (Sold Out!)", deal.x, deal.y)
            return True
        log.info("Trader: no Buy Deal? modal and FREE deal at (%d, %d) is still unclaimed", deal.x, deal.y)
        return False
    finally:
        close(game)


def _norm(text: str) -> str:
    return re.sub(r"\s+", " ", re.sub(r"[^a-z0-9 ]", " ", text.lower())).strip()


def _find_trader_in_village(game: Game) -> tuple[int, int] | None:
    """Locate the Trader tent/cart along the left-edge village road strip."""
    screen = game._current()
    w, h = game.size
    road_strip = Rect(0, int(h * 0.12), int(w * 0.34), int(h * 0.58))
    lines = wordbuttons.read(screen)
    for rect, text in lines:
        norm = _norm(text)
        if ("trader" in norm or norm == "free" or "weekly deals" in norm) and (
            road_strip.x <= rect.x + rect.w // 2 <= road_strip.x + road_strip.w
            and road_strip.y <= rect.y + rect.h // 2 <= road_strip.y + road_strip.h
        ):
            return rect.x + rect.w // 2, rect.y + rect.h // 2
    if game.has("trader/button"):
        btn = game.find("trader/button", region=road_strip)
        if btn is not None:
            return btn.x, btn.y
    if game.has(T.TRADER_FREE):
        badge = game.find(T.TRADER_FREE, FREE_LIKENESS, region=road_strip)
        if badge is not None:
            return badge.x, badge.y
    # Known zoomed-out, centered Trader tent position on the left village road.
    return round(w * 0.175), round(h * 0.38)


def open_and_claim_free(game: Game) -> bool:
    """Navigate from Home Village to Trader -> Weekly Deals and claim strictly FREE deals.

    Preserves all ``claim_free_on_open_trader`` safety checks (green FREE card +
    zero-gem ``Buy Deal?`` guard) and always dismisses any ``Buy Deal?`` / Trader
    dialog before returning.
    """
    from farmbot.tasks import village

    if not available(game):
        return False
    game.refresh()
    if is_open(game):
        return claim_free_on_open_trader(game)
    if not game.has(T.BATTLE) or game.find(T.BATTLE) is None:
        return False

    game.zoom_out()
    spot = _find_trader_in_village(game)
    if spot is None:
        return False
    try:
        game.tap(*spot)
        game.wait(SETTLE_WAIT)
        game.refresh()
        if not is_open(game):
            # If the Trader window opened on another tab (e.g. Raid Medals), switch to Weekly Deals via OCR.
            lines = wordbuttons.read(game._current())
            weekly_tab = next((r for r, t in lines if "weekly deals" in _norm(t)), None)
            if weekly_tab is not None:
                game.tap(weekly_tab.x + weekly_tab.w // 2, weekly_tab.y + weekly_tab.h // 2)
                game.wait(SETTLE_WAIT)
                game.refresh()
        if not is_open(game):
            log.info("Trader: Weekly Deals did not open from village road")
            return False
        return claim_free_on_open_trader(game)
    finally:
        village.close_buy_deal(game)
        close(game)
        game.deselect()
