"""Home Village Shop FREE bundle/offer claimer — strictly zero-cost only.

Safety invariants:
- Verifies Home Village via ``T.BATTLE`` before tapping the bottom-right Shop HUD.
- Confirms Shop opened via WinRT OCR (``Offers`` / ``Special Offers`` / ``Treasure`` / ``Shop``).
- Never taps external Supercell Store, Play Store, or Creator Boost links.
- Dual Zero-Cost Gate on every candidate card before tapping:
  1. Button region is either a bright green pill (HSV H 35..85, S >= 90, V >= 120,
     share >= 0.25), a dark-olive ``Free Gift!`` pill (HSV H 40..65, S >= 110,
     V 75..125, share >= 0.35), OR a dark-teal event bundle banner (HSV H 86..102,
     S >= 130, V 40..135, share >= 0.45) AND OCR on button reads standalone ``"FREE"``
     (never ``"FREE TRIAL"`` / ``"FREEDOM"`` / discount text).
  2. Card + price region contains ZERO real-money currency symbols/tokens AND
     ZERO ``T.GEM`` (``icons/gem.png``) matches.
- Calls ``game.check_in_front()`` before Shop tab/offer taps and after taps.
- Dismisses any overflowing storage / ``Sell for N Gems`` popup via ``T.CLOSE`` (``X``) only.
- Cancels unplaced decoration placement mode via the red ``X`` only (never the green checkmark).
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

# Dark-olive "Free Gift!" footer/pill thresholds (live 860x672 median HSV ~[49, 148, 105]).
# Narrower hue/saturation/value band than FREE_HSV so paid dark-grey/brown/gold/blue
# buttons can never match, while catching shaded olive-green FREE gift pills.
OLIVE_FREE_HSV_LOW = (40, 110, 75)
OLIVE_FREE_HSV_HIGH = (65, 255, 125)
MIN_OLIVE_SHARE = 0.35

# Dark-teal event bundle "FREE" banner thresholds (e.g. Merry Clashmas! Offers card).
# Separates dark teal (H ~94-96, S ~200-215, V ~60-95) from bright blue paid Monthly
# Deal banners (H ~110, V ~165+) and yellow Gold Pass cards (H ~25).
TEAL_FREE_HSV_LOW = (86, 130, 40)
TEAL_FREE_HSV_HIGH = (102, 255, 135)
MIN_TEAL_SHARE = 0.45

GEM_SCALES = (0.45, 0.6, 0.75, 0.9, 1.0, 1.2)
GEM_LIKENESS = 0.78

CURRENCY_SYMBOLS = ("$", "€", "£", "₹", "¥")
CURRENCY_RE = re.compile(
    r"(?:[$€£₹¥]"
    r"|\b(?:usd|eur|gbp|inr|jpy|cad|aud|brl|php|idr|thb|vnd|rm|kr|buy|purchase|gems?|raid|medals?)\b"
    r"|\b\d+[.,]\d{2}\b)",
    re.IGNORECASE,
)
NON_FREE_BUTTON_RE = re.compile(
    r"\b(?:free\s+trial|freedom|trial|discount|off|save)\b",
    re.IGNORECASE,
)
NON_FREE_CARD_RE = re.compile(
    r"\b(?:free\s+trial|freedom)\b",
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
# WinRT OCR read "Unplaced Items" as "UNpIaced$IteMs" on live CoC.
UNPLACED_ITEMS_RE = re.compile(r"unp[li1]aced|special\s*offer\s*received", re.IGNORECASE)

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


def _hsv_share(screen: np.ndarray, rect: Rect, low: tuple[int, int, int], high: tuple[int, int, int]) -> float:
    if screen is None or screen.size == 0 or rect.w <= 0 or rect.h <= 0:
        return 0.0
    h, w = screen.shape[:2]
    x0, y0 = max(rect.x, 0), max(rect.y, 0)
    x1, y1 = min(rect.x + rect.w, w), min(rect.y + rect.h, h)
    if x1 <= x0 or y1 <= y0:
        return 0.0
    hsv = cv2.cvtColor(screen[y0:y1, x0:x1], cv2.COLOR_BGR2HSV)
    mask = cv2.inRange(hsv, np.array(low, np.uint8), np.array(high, np.uint8))
    return float((mask > 0).mean())


def is_green_pill(screen: np.ndarray, rect: Rect) -> bool:
    """Verify ``rect`` has a predominantly green FREE-pill backdrop."""
    return _hsv_share(screen, rect, FREE_HSV_LOW, FREE_HSV_HIGH) >= MIN_GREEN_SHARE


def is_olive_free_pill(screen: np.ndarray, rect: Rect) -> bool:
    """Verify ``rect`` has a predominantly dark-olive ``Free Gift!`` pill backdrop."""
    return _hsv_share(screen, rect, OLIVE_FREE_HSV_LOW, OLIVE_FREE_HSV_HIGH) >= MIN_OLIVE_SHARE


def is_teal_free_backdrop(screen: np.ndarray, rect: Rect) -> bool:
    """Verify ``rect`` has a predominantly dark-teal event bundle FREE backdrop."""
    return _hsv_share(screen, rect, TEAL_FREE_HSV_LOW, TEAL_FREE_HSV_HIGH) >= MIN_TEAL_SHARE


def is_free_backdrop(screen: np.ndarray, rect: Rect) -> bool:
    """Verify ``rect`` has a bright green, dark-olive, or dark-teal FREE backdrop."""
    return (
        is_green_pill(screen, rect)
        or is_olive_free_pill(screen, rect)
        or is_teal_free_backdrop(screen, rect)
    )


def _check_in_front(game: Game) -> None:
    if callable(getattr(game, "check_in_front", None)):
        game.check_in_front()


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

    Requires BOTH a bright green pill, dark-olive ``Free Gift!`` pill, or dark-teal
    event bundle backdrop + standalone OCR ``"FREE"`` on the button (never
    ``FREE TRIAL`` / ``FREEDOM`` / discount text) AND zero currency symbols /
    zero ``T.GEM`` / zero external-link text in the card.
    """
    if not is_free_backdrop(screen, button_rect):
        return False
    btn_raw = [t for r, t in ocr_lines if _intersects(r, button_rect)]
    btn_texts = [_norm(t) for t in btn_raw]
    if not any(txt == "free" for txt in btn_texts):
        return False
    for raw in btn_raw:
        if NON_FREE_BUTTON_RE.search(raw) or has_currency_token(raw) or is_external_link(raw):
            return False

    card_lines = [t for r, t in ocr_lines if _intersects(r, card_rect) or _intersects(r, button_rect)]
    for txt in card_lines:
        if has_currency_token(txt) or is_external_link(txt) or NON_FREE_CARD_RE.search(txt):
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


def _find_decor_cancel_button(screen: np.ndarray) -> tuple[int, int] | None:
    """Locate the small red ``X`` cancel button beside a green checkmark during decor placement."""
    if screen is None or screen.size == 0:
        return None
    h, w = screen.shape[:2]
    sx, sy = w / 860.0, h / 672.0
    scale = min(sx, sy)
    x_off, y_off = int(w * 0.15), int(h * 0.18)
    crop = cv2.cvtColor(screen[y_off : int(h * 0.76), x_off : int(w * 0.85)], cv2.COLOR_BGR2HSV)
    if crop.size == 0:
        return None
    red = (
        ((crop[:, :, 0] <= 8) | (crop[:, :, 0] >= 172))
        & (crop[:, :, 1] >= 160)
        & (crop[:, :, 2] >= 150)
    ).astype(np.uint8)
    green = (
        (crop[:, :, 0] >= 40)
        & (crop[:, :, 0] <= 80)
        & (crop[:, :, 1] >= 150)
        & (crop[:, :, 2] >= 150)
    ).astype(np.uint8)
    min_side = max(8, int(10 * scale))
    max_side = max(24, int(60 * scale))
    min_area = max(40, int(90 * scale * scale))
    dx_min = max(12, int(15 * sx))
    dx_max = max(40, int(80 * sx))
    dy_max = max(10, int(18 * sy))

    def _boxes(mask: np.ndarray) -> list[tuple[int, int, int, int]]:
        count, _, stats, _ = cv2.connectedComponentsWithStats(mask)
        found: list[tuple[int, int, int, int]] = []
        for idx in range(1, count):
            bx, by, bw, bh, area = (int(v) for v in stats[idx])
            if min_side <= bw <= max_side and min_side <= bh <= max_side and area >= min_area:
                found.append((x_off + bx, y_off + by, bw, bh))
        return found

    rboxes = _boxes(red)
    gboxes = _boxes(green)
    best: tuple[int, int] | None = None
    best_dist = float("inf")
    cx_mid, cy_mid = w / 2.0, h / 2.0
    for rx, ry, rw, rh in rboxes:
        rcx, rcy = rx + rw / 2.0, ry + rh / 2.0
        for gx, gy, gw, gh in gboxes:
            gcx, gcy = gx + gw / 2.0, gy + gh / 2.0
            if dx_min <= (gcx - rcx) <= dx_max and abs(gcy - rcy) <= dy_max:
                dist = abs(rcx - cx_mid) + abs(rcy - cy_mid)
                if dist < best_dist:
                    best_dist = dist
                    best = (round(rcx), round(rcy))
    return best


def _cancel_unplaced_decor(game: Game, lines: list[tuple[Rect, str]]) -> bool:
    """If a claimed decor dropped the player into placement mode, cancel via red ``X`` only."""
    if not any(UNPLACED_ITEMS_RE.search(t) for _, t in lines):
        return False
    cancel_spot = _find_decor_cancel_button(game._current())
    if cancel_spot is None:
        return True
    _check_in_front(game)
    log.info("Shop FREE: cancelling unplaced decor placement via red X at (%d, %d)", *cancel_spot)
    game.tap(*cancel_spot)
    game.wait(CLOSE_WAIT)
    game.refresh()
    return True


def _handle_post_claim(game: Game, gem_images: list[np.ndarray]) -> tuple[bool, bool]:
    """Handle post-claim chest/reward/decor/storage-full modals safely without spending gems.

    Returns ``(ok, confirmed)`` where ``confirmed`` is True when a concrete post-claim
    transition (chest room or unplaced decor placement) was observed.
    """
    from farmbot.tasks import village

    game.refresh()
    if village.in_chest_room(game):
        village.open_event_chests(game)
        return True, True

    lines = wordbuttons.read(game._current())
    # Reject any Sell-for-Gems / Storage Full / gem prompt via X ONLY.
    full_text = " ".join(t for _, t in lines)
    w, h = game.size
    modal_rect = Rect(int(w * 0.15), int(h * 0.15), int(w * 0.70), int(h * 0.70))
    shop_open = _is_shop_open(game, lines)
    if STORAGE_GEM_RE.search(full_text) or (
        not shop_open and shows_gem_in_rect(game._current(), modal_rect, gem_images)
    ):
        closes = game.find_all(T.CLOSE) if game.has(T.CLOSE) else []
        if closes:
            inner_x = max(closes, key=lambda m: m.y)
            if inner_x.y > int(h * 0.12):
                log.info("Shop FREE: dismissing storage-full / gem conversion dialog via X")
                game.tap_match(inner_x)
                game.wait(CLOSE_WAIT)
                return False, False

    if not shop_open and _cancel_unplaced_decor(game, lines):
        return True, True

    # Safe reward/continue popups (never Confirm Exit / Buy Deal? / gem Confirm).
    village.clear_popups(game, rounds=3)
    return True, False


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
            max(int(h * 0.16), rect.y - int(h * 0.62)),
            min(w, rect.x + rect.w + max(80, rect.w * 2)) - max(0, rect.x - max(80, rect.w * 2)),
            min(h, rect.y + rect.h + max(24, rect.h)) - max(int(h * 0.16), rect.y - int(h * 0.62)),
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
        _check_in_front(game)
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
            _check_in_front(game)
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
                _check_in_front(game)
                log.info("Shop FREE: tapping verified FREE offer at (%d, %d)", *verified_spot)
                game.tap(*verified_spot)
                game.wait(SETTLE_WAIT)
                _check_in_front(game)
                ok, confirmed = _handle_post_claim(game, gem_images)
                game.refresh()
                if not ok:
                    skipped.append(verified_spot)
                    continue
                if not confirmed and _is_shop_open(game):
                    after_lines = wordbuttons.read(game._current())
                    still_there = any(
                        abs(btn.x + btn.w // 2 - verified_spot[0]) <= SAME_SPOT
                        and abs(btn.y + btn.h // 2 - verified_spot[1]) <= SAME_SPOT
                        and verify_free_offer(game._current(), btn, card, after_lines, gem_images)
                        for btn, card in _candidate_buttons(game._current(), after_lines)
                    )
                    if still_there:
                        log.info("Shop FREE: offer at (%d, %d) remained unchanged; skipping", *verified_spot)
                        skipped.append(verified_spot)
                        continue
                claimed += 1
                skipped.clear()
                log.info("Shop FREE: claimed FREE offer #%d", claimed)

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
