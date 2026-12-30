"""Switching the army to one of the game's Cookbook armies.

Opens Battle → Edit Army → Cookbook tab (located via WinRT OCR), matches the
requested Cookbook army name fuzzily (``NAME_LIKENESS = 0.85``), verifies the
green ``Use``/``Copy``/``Train`` button and any confirmation modal are strictly
zero-gem, and closes the army window cleanly.
"""

from __future__ import annotations

import difflib
import logging
import re
from typing import TYPE_CHECKING

import cv2
import numpy as np

from farmbot.game import Game, T
from farmbot.geometry import Rect
from farmbot.tasks import recipes
from farmbot.tasks.build_list import shows_gems

if TYPE_CHECKING:
    pass

log = logging.getLogger(__name__)

TAB = "cookbook"
NAME_LIKENESS = 0.85
SCROLLS = 6
TAB_READS = 3
READ_GAP = 0.7
TAB_WAIT = 1.5
USE_WAIT = 1.5
CONFIRM_WAIT = 1.0

ACTION_WORDS = ("use", "copy", "train")
CONFIRM_WORDS = ("use", "okay", "ok", "confirm")
GREEN_HUE = (35, 85)
GREEN_SATURATION = 80
GREEN_VALUE = 120
GREEN_SHARE = 0.30


def _is_green_rect(screen: np.ndarray, rect: Rect) -> bool:
    if screen is None or screen.size == 0 or rect.w <= 0 or rect.h <= 0:
        return False
    h, w = screen.shape[:2]
    pad_x, pad_y = max(12, rect.w // 2), max(6, rect.h // 2)
    x0, y0 = max(0, rect.x - pad_x), max(0, rect.y - pad_y)
    x1, y1 = min(w, rect.x + rect.w + pad_x), min(h, rect.y + rect.h + pad_y)
    patch = screen[y0:y1, x0:x1]
    if patch.size == 0:
        return False
    hsv = cv2.cvtColor(patch, cv2.COLOR_BGR2HSV)
    green = (
        (hsv[..., 0] >= GREEN_HUE[0])
        & (hsv[..., 0] <= GREEN_HUE[1])
        & (hsv[..., 1] >= GREEN_SATURATION)
        & (hsv[..., 2] >= GREEN_VALUE)
    )
    return float(green.mean()) >= GREEN_SHARE


def find_cookbook_name(lines: list[tuple[Rect, str]], name: str) -> Rect | None:
    """Find ``name`` among Cookbook OCR lines (fuzzy >= ``NAME_LIKENESS``)."""
    wanted = recipes._alike(name)
    if not wanted:
        return None
    best, score = None, NAME_LIKENESS
    for rect, text in lines:
        read = recipes._alike(text)
        if not read:
            continue
        if re.findall(r"\d+", wanted) and re.findall(r"\d+", read) != re.findall(r"\d+", wanted):
            continue
        likeness = 1.0 if read == wanted else difflib.SequenceMatcher(None, read, wanted).ratio()
        if likeness >= score and (best is None or likeness > score):
            best, score = rect, likeness
    return best


def _find_action_button(screen: np.ndarray, lines: list[tuple[Rect, str]], spot: Rect) -> Rect | None:
    """Find the green ``Use`` / ``Copy`` / ``Train`` button for the entry at ``spot``."""
    h, w = screen.shape[:2]
    # 1. Look for OCR action label ("use" / "copy" / "train") in the entry's band/row.
    candidates: list[Rect] = []
    for rect, text in lines:
        word = recipes.plain(text)
        if word not in ACTION_WORDS:
            continue
        dy = rect.y - spot.y
        if -spot.h <= dy <= 14 * max(spot.h, 16):
            if _is_green_rect(screen, rect):
                candidates.append(rect)
    if candidates:
        return min(candidates, key=lambda r: abs(r.y - spot.y))

    # 2. Fallback: scan green button row below/right of ``spot`` (like recipes._green_above).
    x0 = min(max(spot.x, 0), max(0, w - 180))
    x1 = min(w, max(spot.x + spot.w + 350, w - 40))
    y0 = max(0, spot.y)
    y1 = min(h, spot.y + 12 * max(spot.h, 16))
    band = screen[y0:y1, x0:x1]
    if band.size == 0:
        return None
    hsv = cv2.cvtColor(band, cv2.COLOR_BGR2HSV)
    green = (
        (hsv[..., 0] >= GREEN_HUE[0])
        & (hsv[..., 0] <= GREEN_HUE[1])
        & (hsv[..., 1] >= GREEN_SATURATION)
        & (hsv[..., 2] >= GREEN_VALUE)
    )
    count, _, stats, _ = cv2.connectedComponentsWithStats(green.astype(np.uint8))
    best_btn = None
    best_area = 0
    for i in range(1, count):
        bx, by, bw, bh, area = (int(v) for v in stats[i])
        if bw >= 50 and bh >= 20 and area >= 800 and area > best_area:
            best_area = area
            best_btn = Rect(x0 + bx, y0 + by, bw, bh)
    return best_btn


def _has_gems(game: Game, top: int, bottom: int) -> bool:
    if not game.has(T.GEM):
        log.warning("Cookbook: missing icons/gem template; refusing to tap")
        return True
    entries = game.vision.library.get(T.GEM)
    if not entries:
        log.warning("Cookbook: empty icons/gem template; refusing to tap")
        return True
    [(_, gem)] = entries[:1]
    return shows_gems(game.screen, top, bottom, gem)


def _open_tab(game: Game) -> bool:
    tab = None
    for _ in range(TAB_READS):
        try:
            lines = recipes._read(game)
        except Exception as exc:
            log.warning("Cookbook: the screen's words can't be read here (%s)", exc)
            return False
        tab = next((r for r, t in lines if recipes.plain(t) == TAB), None)
        if tab is not None:
            break
        game.wait(READ_GAP)
    if tab is None:
        log.info("Cookbook: the army window shows no \"Cookbook\" tab")
        return False
    recipes._tap(game, tab)
    game.wait(TAB_WAIT)
    return True


def _confirm_zero_gem(game: Game) -> bool:
    """Confirm a ``Replace army?`` / ``Use army?`` modal if one opened, strictly zero-gem."""
    game.wait(CONFIRM_WAIT)
    lines = recipes._read(game)
    prompts = [t for _, t in lines if any(w in recipes.plain(t) for w in ("replace army", "use army", "overwrite"))]
    if not prompts:
        return True
    _, h = game.size
    if _has_gems(game, int(h * 0.2), int(h * 0.85)):
        log.warning("Cookbook: confirmation modal shows gems — refusing to confirm")
        if game.has(T.CLOSE):
            game.click(T.CLOSE)
        return False
    btn = next(
        (r for r, t in lines if recipes.plain(t) in CONFIRM_WORDS and _is_green_rect(game.screen, r)),
        None,
    )
    if btn is not None:
        recipes._tap(game, btn)
        return True
    if game.has(T.CLOSE):
        game.click(T.CLOSE)
    return False


def use_cookbook(game: Game, name: str) -> bool | None:
    """Load the Cookbook army ``name`` (Battle → Edit Army → Cookbook → Use).

    Returns ``True`` if applied, ``False`` if not found or blocked by gems,
    or ``None`` if the army window / Cookbook tab could not be opened.
    """
    from farmbot.tasks import clan

    if not name or not name.strip():
        return False
    band = clan._open_army(game)
    if band is None:
        return None
    try:
        if not _open_tab(game):
            return None
        last = None
        for _ in range(SCROLLS + 1):
            lines = recipes._read(game)
            spot = find_cookbook_name(lines, name)
            btn = _find_action_button(game.screen, lines, spot) if spot is not None else None
            if btn is not None:
                if _has_gems(game, max(0, spot.y - 20), min(game.size[1], btn.y + btn.h + 40)):
                    log.warning("Cookbook: \"%s\" card shows gems — refusing to use", name)
                    return False
                recipes._tap(game, btn)
                if not _confirm_zero_gem(game):
                    return False
                game.wait(USE_WAIT)
                log.info("Army: the cookbook army \"%s\" is the army now", name)
                return True
            seen = [recipes.plain(t) for _, t in lines]
            if seen == last:
                break
            last = seen
            recipes._scroll(game, lines)
        log.warning("Army: no cookbook army called \"%s\" (Battle, Edit Army, Cookbook): leaving army as is", name)
        return False
    finally:
        clan._close_army(game)
