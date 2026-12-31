"""The game's village export: profile (the badge at the top left) →
Settings → More Settings → down to Data Export → "Copy". The game copies
the village (every building's level, as JSON) to the emulator's
clipboard, which the emulator passes on to Windows' own: read from there.
Whatever was on the PC's clipboard before is put back.

Taps nothing but those: the list scrolls with swipes over its left side,
where the settings' names are, never its buttons (Delete Account is at
its top), and "Copy" is only tapped in the Data Export row."""

from __future__ import annotations

import contextlib
import logging
import os
import re
import tempfile
import time
from collections.abc import Callable, Iterator

import numpy as np

from farmbot import townhall, wordbuttons
from farmbot.game import Game, GameNotInFront, T
from farmbot.geometry import Rect
from farmbot.platform import default_clipboard
from farmbot.platform.base import Clipboard, DeviceError
from farmbot.tasks.village import close_all_windows

log = logging.getLogger(__name__)

PROFILE_AT = (68, 75)  # the player's level badge, top left
# A swipe up over the list's left half: the settings' names, no buttons.
LIST_SWIPE = (411, 684, 411, 274)


def _list_swipe(game: Game) -> tuple[int, int, int, int]:
    """``LIST_SWIPE`` clamped clear of the screen edges (unchanged at 1177x920)."""
    x1, y1, x2, y2 = LIST_SWIPE
    size = getattr(game, "size", None)
    if not size or len(size) != 2:
        return LIST_SWIPE
    w, h = int(size[0]), int(size[1])
    if w <= 0 or h <= 0:
        return LIST_SWIPE
    margin_x = max(1, round(w * 0.05))
    margin_y = max(1, round(h * 0.12))
    max_x = max(margin_x, w - margin_x)
    max_y = max(margin_y, h - margin_y)
    min_y = min(max_y, margin_y)
    return (
        min(max(x1, margin_x), max_x),
        min(max(y1, min_y), max_y),
        min(max(x2, margin_x), max_x),
        min(max(y2, min_y), max_y),
    )
MAX_SWIPES = 10
COPY_WAIT = 8.0  # seconds for the copy to reach Windows' clipboard
FRESH = 300  # an export older than this (seconds) is an earlier one
LOCK_WAIT = 60.0  # another farm reading its export: wait for it

NEEDED = (T.SETTINGS_TAB, T.MORE_SETTINGS, T.DATA_EXPORT, T.EXPORT_COPY, T.CLOSE)

# Timings, in seconds (more above).
LOCK_POLL = 0.5  # between looks at another farm's lock
SETTINGS_TIMEOUT = 4  # for the settings' tab, then More Settings, to show
MORE_SETTINGS_WAIT = 2  # after More Settings, for its list
LIST_SWIPE_WAIT = 0.8  # after swiping the list
LIST_REST = 0.6  # the list coming to rest
COPY_POLL = 0.5  # between looks at the clipboard

PLAYER_TAG_RE = re.compile(r"#\s*([A-Z0-9]{4,12})", re.IGNORECASE)


def _norm(text: str) -> str:
    return re.sub(r"\s+", " ", re.sub(r"[^a-z0-9 ]", " ", text.lower())).strip()


def detect_snow_in_lines(lines: list[tuple[Rect, str]]) -> bool | None:
    """Detect the ``Snow`` toggle (``True`` for ON, ``False`` for OFF, ``None`` if unseen)."""
    if not lines:
        return None
    for _, text in lines:
        norm = _norm(text)
        if re.fullmatch(r"snow(?:fall)?\s+on", norm):
            return True
        if re.fullmatch(r"snow(?:fall)?\s+off", norm):
            return False

    snow_rows = [r for r, t in lines if _norm(t) in ("snow", "snowfall")]
    for sr in snow_rows:
        mid_y = sr.y + sr.h / 2
        row_tol = max(sr.h, 16)
        toggles = [
            (r, _norm(t))
            for r, t in lines
            if r is not sr
            and r.x > sr.x
            and abs((r.y + r.h / 2) - mid_y) <= row_tol
            and _norm(t) in ("on", "off")
        ]
        if toggles:
            _, state = min(toggles, key=lambda item: item[0].x)
            return state == "on"
    return None


def scan_snow(screen: np.ndarray | None) -> bool | None:
    """Inspect a More Settings screenshot for ``Snow`` toggle status."""
    if screen is None or getattr(screen, "size", 0) == 0:
        return None
    try:
        lines = wordbuttons.read(screen)
    except Exception as exc:
        log.debug("More Settings: snow OCR failed: %s", exc)
        return None
    return detect_snow_in_lines(lines)


def extract_player_tag(lines: list[tuple[Rect, str]]) -> str | None:
    """Extract normalized Clash of Clans ``#TAG`` from OCR lines."""
    for _, text in lines:
        m = PLAYER_TAG_RE.search(text or "")
        if m:
            return "#" + m.group(1).upper()
    return None


def _safe_close(game: Game, *, in_front: bool, unwinding: bool) -> None:
    if not in_front:
        return
    if not unwinding:
        close_all_windows(game)
        return
    try:
        close_all_windows(game)
    except (GameNotInFront, DeviceError) as exc:
        log.debug("Couldn't close windows while unwinding export: %s", exc)


def read_player_tag(game: Game) -> str | None:
    """Open the player profile header, read ``#TAG`` via OCR, and close."""
    if not game.has(T.SETTINGS_TAB):
        return None
    in_front = True
    unwinding = False
    try:
        tab = None
        for _ in range(2):
            game.tap(*PROFILE_AT)
            tab = game.wait_for(T.SETTINGS_TAB, timeout=SETTINGS_TIMEOUT)
            if tab is not None:
                break
        if tab is None:
            return None
        lines = wordbuttons.read(game.refresh())
        w, h = game.size
        header = [(r, t) for r, t in lines if r.x < w * 0.65 and r.y < h * 0.55]
        return extract_player_tag(header) or extract_player_tag(lines)
    except GameNotInFront:
        in_front = False
        unwinding = True
        raise
    except BaseException:
        unwinding = True
        raise
    finally:
        _safe_close(game, in_front=in_front, unwinding=unwinding)


def check_snow(game: Game) -> bool | None:
    """Open Profile -> Settings -> More Settings and inspect the ``Snow`` toggle."""
    if not all(game.has(n) for n in (T.SETTINGS_TAB, T.MORE_SETTINGS, T.CLOSE)):
        return None
    in_front = True
    unwinding = False
    try:
        tab = None
        for _ in range(2):
            game.tap(*PROFILE_AT)
            tab = game.wait_for(T.SETTINGS_TAB, timeout=SETTINGS_TIMEOUT)
            if tab is not None:
                break
        if tab is None:
            return None
        game.tap_match(tab)
        more = game.wait_for(T.MORE_SETTINGS, timeout=SETTINGS_TIMEOUT)
        if more is None:
            return None
        game.tap_match(more)
        game.wait(MORE_SETTINGS_WAIT)
        for i in range(MAX_SWIPES + 1):
            game.refresh()
            snow_on = scan_snow(getattr(game, "screen", None))
            if snow_on is not None:
                game._last_snow_on = snow_on
                return snow_on
            if i < MAX_SWIPES:
                game.swipe(*_list_swipe(game), 600)
                game.wait(LIST_SWIPE_WAIT)
        return None
    except GameNotInFront:
        in_front = False
        unwinding = True
        raise
    except BaseException:
        unwinding = True
        raise
    finally:
        _safe_close(game, in_front=in_front, unwinding=unwinding)



@contextlib.contextmanager
def _one_at_a_time(path: str | None = None, wait: float = LOCK_WAIT) -> Iterator[bool]:
    """Farms playing side by side share the PC's clipboard: one export at a
    time. Yields False if another farm's took too long."""
    path = path or os.path.join(tempfile.gettempdir(), "cocfarm-clipboard.lock")
    end = time.monotonic() + wait
    fd = None
    while True:
        try:
            fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
            break
        except FileExistsError:
            try:
                if time.time() - os.path.getmtime(path) > 2 * wait:  # left by a farm that crashed
                    os.unlink(path)
                    continue
            except OSError as exc:  # (the other farm let go meanwhile, or still holds it)
                log.debug("Clipboard lock %s: couldn't check or clear it: %s", path, exc)
            if time.monotonic() >= end:
                break
            time.sleep(LOCK_POLL)
    try:
        yield fd is not None
    finally:
        if fd is not None:
            os.close(fd)
            with contextlib.suppress(OSError):
                os.unlink(path)


def copy_village(game: Game, clipboard: Clipboard | None = None, now: Callable[[], float] = time.time,
                 lock: str | None = None) -> str | None:
    """The village export (the game's JSON), or None if it couldn't be had.
    Leaves the village as it found it, with the windows closed."""
    if not all(game.has(n) for n in NEEDED):
        return None
    clipboard = clipboard or default_clipboard()
    if not clipboard.available():
        return None
    with _one_at_a_time(lock) as mine:
        if not mine:
            log.info("Village data: another farm is reading its own; next round")
            return None
        before = clipboard.text()
        text = None
        in_front = True
        unwinding = False
        try:
            text = _copy(game, clipboard, now)
        except GameNotInFront:
            in_front = False
            unwinding = True
            raise
        except BaseException:
            unwinding = True
            raise
        finally:
            try:
                _safe_close(game, in_front=in_front, unwinding=unwinding)
            finally:
                if before is not None and clipboard.text() != before:
                    clipboard.set_text(before)  # what was copied on the PC, back
        return text


def _copy(game: Game, clipboard: Clipboard, now: Callable[[], float]) -> str | None:
    game._last_snow_on = None
    tab = None
    for _ in range(2):  # (a popup may take the first tap)
        game.tap(*PROFILE_AT)
        tab = game.wait_for(T.SETTINGS_TAB, timeout=SETTINGS_TIMEOUT)
        if tab is not None:
            break
    if tab is None:
        log.info("Village data: the profile didn't open")
        return None
    game.tap_match(tab)
    more = game.wait_for(T.MORE_SETTINGS, timeout=SETTINGS_TIMEOUT)
    if more is None:
        log.info("Village data: no More Settings button in Settings")
        return None
    game.tap_match(more)
    game.wait(MORE_SETTINGS_WAIT)
    row = None
    for i in range(MAX_SWIPES + 1):
        game.refresh()
        if getattr(game, "_last_snow_on", None) is None:
            snow_on = scan_snow(getattr(game, "screen", None))
            if snow_on is not None:
                game._last_snow_on = snow_on
        row = game.find(T.DATA_EXPORT)
        if row is not None or i == MAX_SWIPES:
            break
        game.swipe(*_list_swipe(game), 600)
        game.wait(LIST_SWIPE_WAIT)
    if row is None:
        log.info("Village data: no Data Export in More Settings")
        return None
    game.wait(LIST_REST)
    game.refresh()
    row = game.find(T.DATA_EXPORT) or row
    width = game.size[0] - row.x
    copy = game.find(T.EXPORT_COPY, region=Rect(row.x, max(row.y - row.h, 0), width, 2 * row.h))
    if copy is None:
        log.info("Village data: no Copy button in the Data Export row")
        return None
    asked = now()
    game.tap_match(copy)
    deadline = game.clock() + COPY_WAIT
    while True:
        game.wait(COPY_POLL, exact=True)
        text = clipboard.text()
        village = townhall.parse(text)
        if village is not None and (not village.timestamp or village.timestamp >= asked - FRESH):
            return text
        if game.clock() >= deadline:
            log.info("Village data: the copy didn't reach the PC's clipboard (the emulator's clipboard "
                     "sharing may be off)")
            return None
