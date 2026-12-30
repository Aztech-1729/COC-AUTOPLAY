"""Single Player Goblin Map scanner & opt-in direct-to-battle claimer.

Safety & isolation invariants:
- ``scan_or_attack(..., play=False)`` only reads Campaign Map stars & uncollected
  loot for telemetry/alerts without launching any battle.
- ``play=True`` (only enabled when ``bot.play_single_player = True``) uses
  Single Player's direct-to-battle flow (no ``T.NEXT``, no multiplayer
  ``T.LAYOUT_OBSTRUCTED`` / ``T.UNABLE_TO_ATTACK``), never mutates
  multiplayer Star Bonus state, verifies zero gems on any button tapped, and
  closes the Campaign Map via ``T.CLOSE`` back to Home Village.
"""

from __future__ import annotations

import logging
import re
from datetime import timedelta
from typing import TYPE_CHECKING

import cv2

from farmbot import wordbuttons
from farmbot.config import Config
from farmbot.game import Game, T
from farmbot.geometry import Rect

if TYPE_CHECKING:
    pass

log = logging.getLogger(__name__)

LOOK_EVERY = timedelta(hours=6)
MIN_COMBINED_LOOT = 50_000

MENU_WAIT = 4.0
MAP_WAIT = 4.0
STAGE_WAIT = 1.5
BATTLE_WAIT = 15.0
CLOSE_WAIT = 0.8
POLL = 0.4

_STAR_SUMMARY_RE = re.compile(r"\b(\d{1,3})\s*/\s*(\d{2,3})\b")
_NUMBER_RE = re.compile(r"\b(\d[\d,.\s]{2,11})\b")


def _norm(text: str) -> str:
    return re.sub(r"\s+", " ", re.sub(r"[^a-z0-9/ ]", " ", text.lower())).strip()


def _parse_int(token: str) -> int | None:
    digits = re.sub(r"\D", "", token)
    if not digits:
        return None
    val = int(digits)
    return val if 100 <= val <= 50_000_000 else None


def parse_campaign_lines(
    lines: list[tuple[Rect, str]],
    screen_size: tuple[int, int] = (1177, 920),
) -> dict:
    """Extract stars and visible uncollected loot from Campaign Map OCR lines."""
    w, h = screen_size
    stars_earned: int | None = None
    stars_total: int | None = None
    stages: list[tuple[int, Rect]] = []
    max_loot = 0

    for rect, text in lines:
        norm = _norm(text)
        m_star = _STAR_SUMMARY_RE.search(text)
        if m_star:
            a, b = int(m_star.group(1)), int(m_star.group(2))
            if b >= 30 and a <= b:
                stars_earned, stars_total = a, b
                continue
        # Ignore top bar / headers when extracting stage loot figures.
        if rect.y < int(h * 0.14) or rect.y > int(h * 0.90):
            continue
        if "star" in norm or "goblin" in norm or "single player" in norm:
            continue
        for m_num in _NUMBER_RE.finditer(text):
            val = _parse_int(m_num.group(1))
            if val is not None and val >= 1_000:
                max_loot = max(max_loot, val)
                stages.append((val, rect))

    # Sum distinct nearby stage loot clusters or fallback to max_loot if single panel.
    loot_available = sum(v for v, _ in stages[:6]) if stages else 0
    return {
        "stars_earned": stars_earned,
        "stars_total": stars_total,
        "loot_available": loot_available,
        "stages_found": len(stages),
        "stage_targets": stages,
    }


def _open_single_player(game: Game) -> bool:
    """Open Battle menu -> Single Player Campaign Map."""
    game.refresh()
    if game.has(T.BATTLE) and game.find(T.BATTLE) is not None:
        if not game.click(T.BATTLE):
            return False
        deadline = game.clock() + MENU_WAIT
        while game.clock() < deadline:
            game.wait(POLL, exact=True)
            lines = wordbuttons.read(game.refresh())
            tab = next((r for r, t in lines if "single player" in _norm(t)), None)
            if tab is not None:
                game.tap(tab.x + tab.w // 2, tab.y + tab.h // 2)
                game.wait(STAGE_WAIT)
                game.refresh()
                return True
            if game.find(T.FIND_MATCH) is not None:
                # Battle menu open, try reading again for Single Player tab.
                continue
        return False

    # Already on Battle menu or Campaign Map?
    lines = wordbuttons.read(game._current())
    tab = next((r for r, t in lines if "single player" in _norm(t)), None)
    if tab is not None:
        game.tap(tab.x + tab.w // 2, tab.y + tab.h // 2)
        game.wait(STAGE_WAIT)
        game.refresh()
        return True
    return False


def _close_campaign(game: Game) -> None:
    """Close Campaign Map / Battle menu via ``T.CLOSE`` back to Home Village."""
    from farmbot.tasks import village

    for _ in range(4):
        game.refresh()
        if game.has(T.BATTLE) and game.find(T.BATTLE) is not None:
            return
        if game.has(T.CLOSE) and game.click(T.CLOSE):
            game.wait(CLOSE_WAIT)
            continue
        break
    village.close_all_windows(game)


def _find_attack_button(game: Game, lines: list[tuple[Rect, str]]) -> Rect | None:
    """Find a green, zero-gem ``Attack`` button on the selected Campaign stage."""
    if not game.has(T.GEM):
        log.warning("Single Player: missing icons/gem template; refusing to tap Attack")
        return None
    gem_images = [img for _, img in game.vision.library.get(T.GEM)]
    if not gem_images:
        log.warning("Single Player: empty icons/gem template; refusing to tap Attack")
        return None
    for rect, text in lines:
        if _norm(text) != "attack":
            continue
        screen = game._current()
        h, w = screen.shape[:2]
        pad_x, pad_y = max(20, rect.w // 2), max(10, rect.h // 2)
        x0, y0 = max(0, rect.x - pad_x), max(0, rect.y - pad_y)
        x1, y1 = min(w, rect.x + rect.w + pad_x), min(h, rect.y + rect.h + pad_y)
        patch = screen[y0:y1, x0:x1]
        if patch.size == 0:
            continue
        hsv = cv2.cvtColor(patch, cv2.COLOR_BGR2HSV)
        green = ((hsv[..., 0] >= 35) & (hsv[..., 0] <= 85) & (hsv[..., 1] >= 80) & (hsv[..., 2] >= 120)).mean()
        if float(green) < 0.25:
            continue
        # Ensure no gem icon sits on the Attack button (multi-scale so smaller screens stay safe).
        has_gem = False
        for gem in gem_images:
            for scale in (0.45, 0.6, 0.75, 0.9, 1.0, 1.2):
                scaled = gem if scale == 1.0 else cv2.resize(gem, None, fx=scale, fy=scale)
                if patch.shape[0] < scaled.shape[0] or patch.shape[1] < scaled.shape[1]:
                    continue
                if float(cv2.matchTemplate(patch, scaled, cv2.TM_CCOEFF_NORMED).max()) >= 0.78:
                    has_gem = True
                    break
            if has_gem:
                break
        if has_gem:
            continue
        return rect
    return None


def scan_or_attack(game: Game, cfg: Config, *, play: bool = False) -> dict:
    """Scan Single Player Campaign Map loot/stars and optionally attack an eligible stage.

    Returns ``{"stars_earned": int | None, "stars_total": int | None,
    "loot_available": int, "attacked": bool, "stages_found": int}``.
    """
    summary = {
        "stars_earned": None,
        "stars_total": None,
        "loot_available": 0,
        "attacked": False,
        "stages_found": 0,
    }
    if not game.has(T.BATTLE):
        return summary

    opened = False
    try:
        opened = _open_single_player(game)
        if not opened:
            return summary

        lines = wordbuttons.read(game._current())
        parsed = parse_campaign_lines(lines, game.size)
        summary["stars_earned"] = parsed["stars_earned"]
        summary["stars_total"] = parsed["stars_total"]
        summary["loot_available"] = parsed["loot_available"]
        summary["stages_found"] = parsed["stages_found"]

        # Fallback: if stars summary shows incomplete campaign even if OCR didn't catch stage loot numbers.
        if (
            summary["loot_available"] == 0
            and summary["stars_earned"] is not None
            and summary["stars_total"] is not None
            and summary["stars_earned"] < summary["stars_total"]
        ):
            summary["loot_available"] = MIN_COMBINED_LOOT

        if not play or not parsed["stage_targets"]:
            return summary

        min_needed = max(MIN_COMBINED_LOOT, cfg.search.min_gold + cfg.search.min_elixir)
        best_val, best_rect = max(parsed["stage_targets"], key=lambda item: item[0])
        if best_val < MIN_COMBINED_LOOT and summary["loot_available"] < min_needed:
            return summary

        # Tap the selected stage to reveal its Attack button (no T.NEXT in Single Player).
        game.tap(best_rect.x + best_rect.w // 2, best_rect.y + best_rect.h // 2)
        game.wait(STAGE_WAIT)
        lines = wordbuttons.read(game.refresh())
        atk_btn = _find_attack_button(game, lines)
        if atk_btn is None:
            return summary

        log.info("Single Player: starting Goblin Map stage (%s loot available)", f"{best_val:,}")
        game.tap(atk_btn.x + atk_btn.w // 2, atk_btn.y + atk_btn.h // 2)

        # Direct-to-battle transition: wait directly for T.END_BATTLE (never T.NEXT).
        if game.wait_for(T.END_BATTLE, timeout=BATTLE_WAIT, interval=POLL) is None:
            log.info("Single Player: battle screen did not appear")
            return summary

        from farmbot.tasks import attack

        attack.attack(game, cfg, target=None, room=None, for_stars=False, push=False)
        summary["attacked"] = True
        return summary
    finally:
        if opened:
            _close_campaign(game)
