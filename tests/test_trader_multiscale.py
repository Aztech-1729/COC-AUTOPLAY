"""Regression tests for Trader multi-scale matching at 860x672 with strict zero-gem safety."""

from __future__ import annotations

from pathlib import Path
from types import SimpleNamespace
from unittest.mock import MagicMock

import cv2
import numpy as np
import pytest

from farmbot.game import T
from farmbot.geometry import Rect
from farmbot.tasks import trader
from farmbot.vision import Match, TemplateLibrary


def _real_library() -> TemplateLibrary:
    return TemplateLibrary(Path("templates"))


def _real_template_game(screen: np.ndarray, lib: TemplateLibrary) -> MagicMock:
    """Mock Game whose unscaled find/find_all return empty (simulating 860x672 mismatch)."""
    game = MagicMock()
    game.screen = screen
    game.size = (screen.shape[1], screen.shape[0])
    game.vision = SimpleNamespace(library=lib)
    game.region.side_effect = lambda r: r if isinstance(r, Rect) else Rect(*r)
    game.has.side_effect = lib.has
    game.find.return_value = None
    game.find_all.return_value = []
    return game


def _paste(canvas: np.ndarray, patch: np.ndarray, x: int, y: int) -> None:
    h, w = patch.shape[:2]
    canvas[y : y + h, x : x + w] = patch


def _degrade_to_mid_score(
    canvas: np.ndarray, tmpl: np.ndarray, x: int, y: int, scale: float
) -> tuple[np.ndarray, float]:
    """Place a scaled template with mild blur/noise so its best score lands in [0.74, 0.85)."""
    scaled = cv2.resize(tmpl, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
    # Try increasing blur/blend until matchTemplate score lands squarely inside [0.74, 0.85).
    for sigma, alpha in ((0.0, 1.0), (1.0, 0.72), (1.4, 0.65), (1.8, 0.58), (2.2, 0.50)):
        trial = canvas.copy()
        patch = scaled if sigma == 0.0 else cv2.GaussianBlur(scaled, (0, 0), sigma)
        if alpha < 1.0:
            bg = trial[y : y + patch.shape[0], x : x + patch.shape[1]].astype(np.float32)
            patch = np.clip(patch.astype(np.float32) * alpha + bg * (1.0 - alpha), 0, 255).astype(np.uint8)
        _paste(trial, patch, x, y)
        score = float(cv2.matchTemplate(trial, scaled, cv2.TM_CCOEFF_NORMED).max())
        if trader.TRADER_TITLE_LIKENESS <= score < trader.TITLE_LIKENESS:
            return trial, score
    raise AssertionError("could not synthesize mid-confidence trader/title frame")


def test_thresholds_remain_strict_for_buy_deal_and_free_label() -> None:
    assert trader.TITLE_LIKENESS == 0.85
    assert trader.FREE_LIKENESS == 0.85
    assert trader.TRADER_TITLE_LIKENESS < trader.TITLE_LIKENESS


def test_is_open_accepts_860x672_title_with_ocr_and_rejects_without(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    lib = _real_library()
    title_tmpl = lib.get(T.TRADER_TITLE)[0][1]
    base = np.full((672, 860, 3), (60, 60, 60), dtype=np.uint8)
    screen, score = _degrade_to_mid_score(base, title_tmpl, 320, 48, scale=0.75)
    assert trader.TRADER_TITLE_LIKENESS <= score < trader.TITLE_LIKENESS

    game = _real_template_game(screen, lib)

    # With OCR confirming "Weekly Deals" -> open!
    monkeypatch.setattr(
        trader.wordbuttons,
        "read",
        lambda img: [(Rect(320, 48, 220, 36), "Weekly Deals")],
    )
    assert trader.is_open(game) is True

    # Without "Weekly Deals" in header OCR -> fail closed!
    monkeypatch.setattr(
        trader.wordbuttons,
        "read",
        lambda img: [(Rect(320, 48, 220, 36), "Special Offers")],
    )
    assert trader.is_open(game) is False

    # OCR exception -> fail closed!
    def _boom(_img: np.ndarray):
        raise RuntimeError("OCR offline")

    monkeypatch.setattr(trader.wordbuttons, "read", _boom)
    assert trader.is_open(game) is False


def test_find_free_deal_and_claimed_check_work_at_860x672_scale(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    lib = _real_library()
    title_tmpl = lib.get(T.TRADER_TITLE)[0][1]
    free_tmpl = lib.get(T.TRADER_FREE)[0][1]

    screen = np.full((672, 860, 3), (65, 65, 65), dtype=np.uint8)
    # Place clean scaled title header (score >= 0.85) so is_open succeeds without OCR.
    _paste(screen, cv2.resize(title_tmpl, None, fx=0.75, fy=0.75, interpolation=cv2.INTER_AREA), 320, 48)
    # Draw bright green FREE card at 860x672 grid coords.
    scaled_free = cv2.resize(free_tmpl, None, fx=0.73, fy=0.73, interpolation=cv2.INTER_AREA)
    screen[170:320, 250:390] = (40, 220, 110)
    _paste(screen, scaled_free, 275, 310)

    monkeypatch.setattr(trader.wordbuttons, "read", lambda img: [])
    game = _real_template_game(screen, lib)

    hit = trader.find_free_deal(game)
    assert hit is not None
    assert hit.score >= trader.FREE_LIKENESS
    # Still visible & green -> NOT claimed!
    assert trader._deal_is_claimed(game, hit) is False

    # Beige paid card with same scaled FREE label must be rejected.
    paid = screen.copy()
    paid[170:320, 250:390] = (200, 215, 225)
    assert trader.find_free_deal(_real_template_game(paid, lib)) is None


def test_confirm_is_free_rejects_scaled_gem_icon_at_860x672() -> None:
    lib = _real_library()
    free_tmpl = lib.get(T.TRADER_FREE)[0][1]
    gem_tmpl = lib.get(T.GEM)[0][1]

    screen = np.full((672, 860, 3), (45, 45, 45), dtype=np.uint8)
    scaled_free = cv2.resize(free_tmpl, None, fx=0.73, fy=0.73, interpolation=cv2.INTER_AREA)
    scaled_gem = cv2.resize(gem_tmpl, None, fx=0.70, fy=0.70, interpolation=cv2.INTER_AREA)
    _paste(screen, scaled_free, 385, 390)
    _paste(screen, scaled_gem, 490, 390)

    title_hit = Match(T.BUY_DEAL_TITLE, 430, 230, 0.99, 160, 40)
    game = _real_template_game(screen, lib)
    game.find.side_effect = lambda name, threshold=None, region=None: (
        title_hit if name == T.BUY_DEAL_TITLE else None
    )

    # Even though unscaled game.find(T.GEM) returned None, multi-scale gem check blocks it!
    assert trader.confirm_is_free(game) is None

    # Removing the scaled gem icon allows the strictly verified FREE button.
    no_gem_screen = np.full((672, 860, 3), (45, 45, 45), dtype=np.uint8)
    _paste(no_gem_screen, scaled_free, 385, 390)
    game_safe = _real_template_game(no_gem_screen, lib)
    game_safe.find.side_effect = lambda name, threshold=None, region=None: (
        title_hit if name == T.BUY_DEAL_TITLE else None
    )
    allowed = trader.confirm_is_free(game_safe)
    assert allowed is not None
    assert allowed.score >= trader.FREE_LIKENESS
