"""Home Village Shop FREE bundle/offer claimer — strictly zero-cost only.

Safety invariants:
- Verifies Home Village via ``T.BATTLE`` before tapping the bottom-right Shop HUD.
- Confirms Shop opened via WinRT OCR (``Offers`` / ``Special Offers`` / ``Treasure`` / ``Shop``).
- Never taps external Supercell Store, Play Store, or Creator Boost links.
- Dual Zero-Cost Gate on every candidate card before tapping:
  1. Button region is green (HSV H 35..85, S >= 90, V >= 120, share >= 0.25) AND
     OCR on button reads standalone ``"FREE"``.
  2. Card + price region contains ZERO real-money currency symbols/tokens AND
     ZERO ``T.GEM`` (``icons/gem.png``) matches.
- Dismisses any overflowing storage / ``Sell for N Gems`` popup via ``T.CLOSE`` (``X``) only.
- Always closes the Shop via ``T.CLOSE`` (never Android Back).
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
    pass

log = logging.getLogger(__name__)

LOOK_EVERY = timedelta(hours=4)

# Green "FREE" pill button thresholds (OpenCV HSV: H 0-179, S 0-255, V 0-255).
FREE_HSV_LOW = (35, 90, 120)
FREE_HSV_HIGH = (85, 255, 255)
MIN_GREEN_SHARE = 0.25

GEM_SCALES = (0.45, 0.6, 0.75, 0.9, 1.0, 1.2)
GEM_LIKENESS = 0.78

CURRENCY_SYMBOLS = ("$", "€", "£", "₹", "¥")
CURRENCY_RE = re.compile(
    r"(?:[$€£₹¥]"
    r"|\b(?:usd|eur|gbp|inr|jpy|cad|aud|brl|php|idr|thb|vnd|rm|kr|buy|purchase|gems?|raid|medals?)\b"
    r"|\b\d+[.,]\d{2}\b)",
    re.IGNORECASE,
)
EXTERNAL_LINK_RE = re.compile(
    r"\b(?:supercell\s*store|creator|boost|code|play\s*store|visit|website|web\s*shop)\b",
    re.IGNORECASE,
)
STORAGE_GEM_RE = re.compile(
    r"\b(?:storage\s*full|not\s*enough\s*space|convert|sell\s*for|gems?)\b",
    re.IGNORECASE,
)

SHOP_HEADERS = ("offers", "special offers", "treasure", "shop", "resources", "army", "defenses")
OPEN_WAIT = 1.6
SETTLE_WAIT = 1.0
SWIPE_WAIT = 0.8
CLOSE_WAIT = 0.8
MAX_CLAIMS = 10
MAX_SCROLLS = 3
SAME_SPOT = 40


def _norm(text: str) -> str:
    return re.sub(r"\s+", " ", re.sub(r"[^a-z0-9 ]", " ", text.lower())).strip()


def has_currency_token(text: str) -> bool:
    """Return True if ``text`` contains any real-money currency symbol or price token."""
    if not text:
        return False
    if any(sym in text for sym in CURRENCY_SYMBOLS):
        return True
    return bool(CURRENCY_RE.search(text))


def is_external_link(text: str) -> bool:
    """Return True if ``text`` refers to an external store / creator boost / web link."""
    return bool(text and EXTERNAL_LINK_RE.search(text))


def is_green_pill(screen: np.ndarray, rect: Rect) -> bool:
    """Verify ``rect`` has a predominantly green FREE-pill backdrop."""
    if screen is None or screen.size == 0 or rect.w <= 0 or rect.h <= 0:
        return False
    h, w = screen.shape[:2]
    x0, y0 = max(rect.x, 0), max(rect.y, 0)
    x1, y1 = min(rect.x + rect.w, w), min(rect.y + rect.h, h)
    if x1 <= x0 or y1 <= y0:
        return False
    hsv = cv2.cvtColor(screen[y0:y1, x0:x1], cv2.COLOR_BGR2HSV)
    mask = cv2.inRange(hsv, np.array(FREE_HSV_LOW, np.uint8), np.array(FREE_HSV_HIGH, np.uint8))
    return float((mask > 0).mean()) >= MIN_GREEN_SHARE


def shows_gem_in_rect(screen: np.ndarray, rect: Rect, gem_images: list[np.ndarray]) -> bool:
    """Return True if any ``gem_images`` template matches inside ``rect`` (or if none given)."""
    if not gem_images:
        return True  # Fail closed when gem icon cannot be checked.
    if screen is None or screen.size == 0 or rect.w <= 0 or rect.h <= 0:
        return True
    h, w = screen.shape[:2]
    x0, y0 = max(rect.x, 0), max(rect.y, 0)
    x1, y1 = min(rect.x + rect.w, w), min(rect.y + rect.h, h)
    crop = screen[y0:y1, x0:x1]
    if crop.size == 0:
        return True
    for gem in gem_images:
        for scale in GEM_SCALES:
            scaled = gem if scale == 1.0 else cv2.resize(gem, None, fx=scale, fy=scale)
            if crop.shape[0] < scaled.shape[0] or crop.shape[1] < scaled.shape[1]:
                continue
            if float(cv2.matchTemplate(crop, scaled, cv2.TM_CCOEFF_NORMED).max()) >= GEM_LIKENESS:
                return True
    return False


def _intersects(a: Rect, b: Rect) -> bool:
    return a.x < b.x + b.w and b.x < a.x + a.w and a.y < b.y + b.h and b.y < a.y + a.h


def verify_free_offer(
    screen: np.ndarray,
    button_rect: Rect,
    card_rect: Rect,
    ocr_lines: list[tuple[Rect, str]],
    gem_images: list[np.ndarray],
) -> bool:
    """Dual zero-cost verification gate for a Shop offer card.

    Requires BOTH green pill + standalone OCR ``"FREE"`` on the button AND
    zero currency symbols / zero ``T.GEM`` / zero external-link text in the card.
    """
    if not is_green_pill(screen, button_rect):
        return False
    btn_texts = [_norm(t) for r, t in ocr_lines if _intersects(r, button_rect)]
    if not any(txt == "free" for txt in btn_texts):
        return False

    card_lines = [t for r, t in ocr_lines if _intersects(r, card_rect) or _intersects(r, button_rect)]
    for txt in card_lines:
        if has_currency_token(txt) or is_external_link(txt):
            return False

    # Inspect card + button combined bounds for any gem icon.
    x0 = min(card_rect.x, button_rect.x)
    y0 = min(card_rect.y, button_rect.y)
    x1 = max(card_rect.x + card_rect.w, button_rect.x + button_rect.w)
    y1 = max(card_rect.y + card_rect.h, button_rect.y + button_rect.h)
    return not shows_gem_in_rect(screen, Rect(x0, y0, x1 - x0, y1 - y0), gem_images)


def _is_shop_open(game: Game, lines: list[tuple[Rect, str]] | None = None) -> bool:
    lines = lines if lines is not None else wordbuttons.read(game._current())
    w, h = game.size
    header_texts = [_norm(t) for r, t in lines if r.y < int(h * 0.25) and r.x < int(w * 0.95)]
    has_header = any(any(hdr in t for hdr in SHOP_HEADERS) for t in header_texts)
    has_close = game.has(T.CLOSE) and game.find(T.CLOSE) is not None
    return has_header and (has_close or any(t in ("offers", "special offers", "treasure") for t in header_texts))


def _find_shop_button(game: Game) -> tuple[int, int] | None:
    """Locate the bottom-right Shop button on Home Village (requires ``T.BATTLE``)."""
    if not game.has(T.BATTLE) or game.find(T.BATTLE) is None:
        return None
    w, h = game.size
    lines = wordbuttons.read(game._current())
    for rect, text in lines:
        if _norm(text) == "shop" and rect.x >= int(w * 0.78) and rect.y >= int(h * 0.75):
            return rect.x + rect.w // 2, rect.y + rect.h // 2
    # HUD fallback only after T.BATTLE verified Home Village is in front.
    return round(0.94 * w), round(0.89 * h)


def _close_shop(game: Game) -> None:
    """Close Shop and any nested popups via ``T.CLOSE`` (X) only."""
    for _ in range(4):
        game.refresh()
        if game.has(T.BATTLE) and game.find(T.BATTLE) is not None and not _is_shop_open(game):
            return
        closes = game.find_all(T.CLOSE) if game.has(T.CLOSE) else []
        if not closes:
            return
        target = max(closes, key=lambda m: (m.y, m.x))
        game.tap_match(target)
        game.wait(CLOSE_WAIT)


def _handle_post_claim(game: Game, gem_images: list[np.ndarray]) -> bool:
    """Handle post-claim chest/reward/storage-full modals safely without spending gems."""
    from farmbot.tasks import village

    game.refresh()
    if village.in_chest_room(game):
        village.open_event_chests(game)
        return True

    lines = wordbuttons.read(game._current())
    # Reject any Sell-for-Gems / Storage Full / gem prompt via X ONLY.
    full_text = " ".join(t for _, t in lines)
    w, h = game.size
    modal_rect = Rect(int(w * 0.15), int(h * 0.15), int(w * 0.70), int(h * 0.70))
    if STORAGE_GEM_RE.search(full_text) or (
        not _is_shop_open(game, lines) and shows_gem_in_rect(game._current(), modal_rect, gem_images)
    ):
        closes = game.find_all(T.CLOSE) if game.has(T.CLOSE) else []
        if closes:
            inner_x = max(closes, key=lambda m: m.y)
            if inner_x.y > int(h * 0.12):
                log.info("Shop FREE: dismissing storage-full / gem conversion dialog via X")
                game.tap_match(inner_x)
                game.wait(CLOSE_WAIT)
                return False

    # Safe reward/continue popups (never Confirm Exit / Buy Deal? / gem Confirm).
    village.clear_popups(game, rounds=3)
    return True


def _candidate_buttons(screen: np.ndarray, lines: list[tuple[Rect, str]]) -> list[tuple[Rect, Rect]]:
    """Find candidate ``(button_rect, card_rect)`` pairs whose OCR reads ``FREE``."""
    h, w = screen.shape[:2]
    candidates: list[tuple[Rect, Rect]] = []
    for rect, text in lines:
        if _norm(text) != "free":
            continue
        if is_external_link(text):
            continue
        # Ignore top nav bar / tabs and extreme bottom edge.
        if rect.y < int(h * 0.18) or rect.y > int(h * 0.90):
            continue
        # Expand OCR text box slightly to cover the green pill and surrounding card.
        pad_x = max(18, rect.w // 2)
        pad_y = max(8, rect.h // 2)
        btn = Rect(
            max(0, rect.x - pad_x),
            max(0, rect.y - pad_y),
            min(w, rect.x + rect.w + pad_x) - max(0, rect.x - pad_x),
            min(h, rect.y + rect.h + pad_y) - max(0, rect.y - pad_y),
        )
        card = Rect(
            max(0, rect.x - max(80, rect.w * 2)),
            max(int(h * 0.16), rect.y - int(h * 0.36)),
            min(w, rect.x + rect.w + max(80, rect.w * 2)) - max(0, rect.x - max(80, rect.w * 2)),
            min(h, rect.y + rect.h + max(24, rect.h)) - max(int(h * 0.16), rect.y - int(h * 0.36)),
        )
        candidates.append((btn, card))
    return candidates


def claim_free_offers(game: Game) -> int:
    """Open the Home Village Shop and claim strictly verified ``FREE`` offers.

    Returns the number of free offers claimed. Never spends gems or real currency
    and never clicks external store links.
    """
    if not game.has(T.CLOSE):
        return 0
    if not game.has(T.GEM):
        log.warning("Shop FREE: missing icons/gem template; refusing to tap")
        return 0
    gem_images = [img for _, img in game.vision.library.get(T.GEM)]
    if not gem_images:
        return 0

    game.refresh()
    already_open = _is_shop_open(game)
    if not already_open:
        spot = _find_shop_button(game)
        if spot is None:
            return 0
        game.tap(*spot)
        game.wait(OPEN_WAIT)
        if callable(getattr(game, "check_in_front", None)):
            game.check_in_front()
        game.refresh()
        if not _is_shop_open(game):
            log.info("Shop FREE: Shop window did not open")
            _close_shop(game)
            return 0

    claimed = 0
    skipped: list[tuple[int, int]] = []
    w, h = game.size
    try:
        # Ensure Special Offers / Offers tab is active if visible via OCR.
        lines = wordbuttons.read(game._current())
        offers_tab = next(
            (r for r, t in lines if _norm(t) in ("offers", "special offers") and r.y < int(h * 0.22)),
            None,
        )
        if offers_tab is not None:
            game.tap(offers_tab.x + offers_tab.w // 2, offers_tab.y + offers_tab.h // 2)
            game.wait(SETTLE_WAIT)
            game.refresh()

        for _scroll in range(MAX_SCROLLS + 1):
            while claimed < MAX_CLAIMS:
                if not _is_shop_open(game):
                    break
                lines = wordbuttons.read(game._current())
                verified_spot: tuple[int, int] | None = None
                for btn, card in _candidate_buttons(game._current(), lines):
                    cx, cy = btn.x + btn.w // 2, btn.y + btn.h // 2
                    if any(abs(cx - sx) <= SAME_SPOT and abs(cy - sy) <= SAME_SPOT for sx, sy in skipped):
                        continue
                    if verify_free_offer(game._current(), btn, card, lines, gem_images):
                        verified_spot = (cx, cy)
                        break
                if verified_spot is None:
                    break
                log.info("Shop FREE: tapping verified FREE offer at (%d, %d)", *verified_spot)
                game.tap(*verified_spot)
                game.wait(SETTLE_WAIT)
                if callable(getattr(game, "check_in_front", None)):
                    game.check_in_front()
                if _handle_post_claim(game, gem_images):
                    claimed += 1
                    skipped.clear()
                    log.info("Shop FREE: claimed FREE offer #%d", claimed)
                else:
                    skipped.append(verified_spot)
                game.refresh()

            if _scroll >= MAX_SCROLLS or not _is_shop_open(game):
                break
            before_gray = cv2.cvtColor(game._current(), cv2.COLOR_BGR2GRAY)
            game.swipe(int(w * 0.80), int(h * 0.52), int(w * 0.25), int(h * 0.52), 500)
            game.wait(SWIPE_WAIT)
            game.refresh()
            after_gray = cv2.cvtColor(game._current(), cv2.COLOR_BGR2GRAY)
            if float(np.abs(after_gray.astype(np.int16) - before_gray.astype(np.int16)).mean()) < 2.5:
                break
            skipped.clear()
    finally:
        _close_shop(game)
    return claimed
