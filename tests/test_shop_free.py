"""Regression tests for Shop FREE offer verification (incl. dark-olive Free Gift! pill)."""

from __future__ import annotations

import cv2
import numpy as np
import pytest

from farmbot.geometry import Rect
from farmbot.tasks import shop


def _bgr_from_hsv(h: int, s: int, v: int) -> tuple[int, int, int]:
    pixel = np.uint8([[[h, s, v]]])
    bgr = cv2.cvtColor(pixel, cv2.COLOR_HSV2BGR)[0, 0]
    return int(bgr[0]), int(bgr[1]), int(bgr[2])


def _solid_screen(h: int, s: int, v: int, size: tuple[int, int] = (860, 672)) -> np.ndarray:
    w, height = size
    return np.full((height, w, 3), _bgr_from_hsv(h, s, v), dtype=np.uint8)


def _dummy_gem() -> np.ndarray:
    # Textured template unlikely to match a flat synthetic backdrop.
    gem = np.zeros((24, 24, 3), dtype=np.uint8)
    gem[4:20, 4:20] = (20, 220, 40)
    gem[8:16, 8:16] = (255, 255, 255)
    return gem


def test_dark_olive_free_gift_pill_passes_without_broadening_paid_colors() -> None:
    # Observed live 860x672 Free Gift! footer median HSV: [49, 148, 105].
    olive_screen = _solid_screen(49, 148, 105)
    btn = Rect(120, 420, 120, 44)
    card = Rect(80, 180, 200, 290)
    ocr = [(Rect(150, 430, 60, 24), "FREE"), (Rect(110, 220, 120, 24), "Free Gift!")]

    assert shop.FREE_HSV_LOW == (35, 90, 120)
    assert shop.is_green_pill(olive_screen, btn) is False
    assert shop.is_olive_free_pill(olive_screen, btn) is True
    assert shop.is_free_backdrop(olive_screen, btn) is True
    assert shop.verify_free_offer(olive_screen, btn, card, ocr, [_dummy_gem()]) is True


def test_bright_green_and_dark_teal_free_backdrops_still_pass() -> None:
    btn = Rect(120, 420, 120, 44)
    card = Rect(80, 180, 200, 290)
    ocr = [(Rect(150, 430, 60, 24), "FREE")]

    green_screen = _solid_screen(55, 180, 180)
    teal_screen = _solid_screen(95, 205, 80)

    assert shop.is_green_pill(green_screen, btn) is True
    assert shop.verify_free_offer(green_screen, btn, card, ocr, [_dummy_gem()]) is True
    assert shop.is_teal_free_backdrop(teal_screen, btn) is True
    assert shop.verify_free_offer(teal_screen, btn, card, ocr, [_dummy_gem()]) is True


@pytest.mark.parametrize(
    ("hsv", "label"),
    [
        ((25, 200, 180), "bright gold pass"),
        ((25, 200, 105), "dark gold"),
        ((110, 200, 170), "bright blue monthly deal"),
        ((110, 200, 105), "dark blue"),
        ((145, 180, 105), "dark purple"),
        ((49, 40, 105), "desaturated olive grey"),
        ((49, 148, 50), "near-black shadow"),
    ],
)
def test_olive_threshold_rejects_paid_and_muted_backdrops(
    hsv: tuple[int, int, int], label: str
) -> None:
    screen = _solid_screen(*hsv)
    btn = Rect(120, 420, 120, 44)
    card = Rect(80, 180, 200, 290)
    ocr = [(Rect(150, 430, 60, 24), "FREE")]

    assert shop.is_olive_free_pill(screen, btn) is False, label
    assert shop.verify_free_offer(screen, btn, card, ocr, [_dummy_gem()]) is False, label


def test_dark_olive_free_gift_fails_closed_on_gem_missing_template_or_paid_text() -> None:
    olive_screen = _solid_screen(49, 148, 105)
    btn = Rect(120, 420, 120, 44)
    card = Rect(80, 180, 200, 290)
    ocr_free = [(Rect(150, 430, 60, 24), "FREE")]
    gem = _dummy_gem()

    # Fail closed when gem template list is empty.
    assert shop.verify_free_offer(olive_screen, btn, card, ocr_free, []) is False

    # Fail closed when gem icon appears inside card or button.
    with_gem = olive_screen.copy()
    with_gem[300:324, 150:174] = gem
    assert shop.verify_free_offer(with_gem, btn, card, ocr_free, [gem]) is False

    # Fail closed on non-FREE / currency / external-link text.
    for bad_text in (
        "FREE TRIAL",
        "FREEDOM",
        "$0.89",
        "500 Gems",
        "Raid Medals",
        "Supercell Store",
    ):
        ocr_bad = [*ocr_free, (Rect(110, 220, 120, 24), bad_text)]
        assert shop.verify_free_offer(olive_screen, btn, card, ocr_bad, [gem]) is False
