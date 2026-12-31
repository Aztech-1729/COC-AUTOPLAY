"""Dark Elixir drill Lightning-strike planner & runner (ported from BilinP/COCFARM 23c659d3 & 02aabe50).

Supports both:
- Fixed strikes per drill (``count`` in ``1..4``, default ``3`` — drops that many Lightning Spells per drill in one go).
- Adaptive mode (``count == 0``): drops one spell at a time and stops moving onto the next drill when a strike brings
  clearly less dark elixir than the previous strike (``< LAST_SHARE``), brings under ``LEAST_GAIN``, or hits ``MOST_ON_ONE``.
"""

from __future__ import annotations

import logging
from collections.abc import Callable
from dataclasses import dataclass

from farmbot.geometry import Point

log = logging.getLogger(__name__)

DEFAULT_LIGHTNINGS = 3
MOST_ON_ONE = 4
LAST_SHARE = 0.9
LEAST_GAIN = 200
MOST_GAIN = 0.25
STRIKE_WAIT = 2.5


@dataclass(frozen=True)
class DrillStrikeSummary:
    """Aggregate result of a dark-elixir drill zap pass."""

    drills_targeted: int = 0
    spells_cast: int = 0
    dark_gained: int = 0
    stopped_early: bool = False


def clamp_lightnings(value: int | None) -> int:
    """Normalize drill Lightning count: ``0`` (adaptive) or ``1..MOST_ON_ONE`` (default ``3``)."""
    if value is None:
        return DEFAULT_LIGHTNINGS
    v = int(value)
    if v <= 0:
        return 0
    return min(v, MOST_ON_ONE)


def is_suspect_drop(before: int | None, after: int | None) -> bool:
    """True when a single strike looks like a truncated OCR read (``> MOST_GAIN`` of remaining dark)."""
    if before is None or after is None or before <= 0:
        return False
    return (before - after) > before * MOST_GAIN


def settle_dark_read(before: int | None, read_fn: Callable[[], int | None]) -> int | None:
    """Re-read once when a drop exceeds ``MOST_GAIN``, keeping the higher reading to guard against OCR truncation."""
    now = read_fn()
    if now is None or not is_suspect_drop(before, now):
        return now
    again = read_fn()
    if again is None:
        return None
    return max(now, again)


def should_strike_again(prev_gain: int | None, last_gain: int, strikes_on_drill: int) -> bool:
    """Adaptive stopping rule for ``count == 0`` on one drill."""
    if strikes_on_drill >= MOST_ON_ONE:
        return False
    if last_gain < LEAST_GAIN:
        return False
    return prev_gain is None or last_gain >= prev_gain * LAST_SHARE


def zap_drills(
    drills: list[Point],
    spells_available: int,
    cast_at: Callable[[Point], None],
    read_dark: Callable[[], int | None],
    count: int = DEFAULT_LIGHTNINGS,
    wait_fn: Callable[[float], None] | None = None,
) -> DrillStrikeSummary:
    """Cast Lightning Spells onto ``drills`` in order (fixed ``count`` 1..4, or adaptive ``0``).

    Stops immediately when ``spells_available`` runs out. Never raises on a missing OCR reading.
    """
    per_drill = clamp_lightnings(count)
    remaining = max(0, int(spells_available))
    if not drills or remaining <= 0:
        return DrillStrikeSummary()

    targeted = 0
    cast = 0
    total_gain = 0
    stopped_early = False
    current_dark = read_dark()

    for drill in drills:
        if remaining <= 0:
            stopped_early = True
            break
        targeted += 1
        if per_drill > 0:
            burst = min(per_drill, remaining)
            for _ in range(burst):
                cast_at(drill)
                cast += 1
                remaining -= 1
            if wait_fn is not None:
                wait_fn(STRIKE_WAIT)
            after = settle_dark_read(current_dark, read_dark)
            if current_dark is not None and after is not None and after <= current_dark:
                total_gain += current_dark - after
            current_dark = after
            continue

        # Adaptive mode (0): one strike at a time.
        prev_gain: int | None = None
        on_drill = 0
        while remaining > 0 and on_drill < MOST_ON_ONE:
            cast_at(drill)
            cast += 1
            remaining -= 1
            on_drill += 1
            if wait_fn is not None:
                wait_fn(STRIKE_WAIT)
            after = settle_dark_read(current_dark, read_dark)
            if current_dark is None or after is None or after > current_dark:
                current_dark = after
                break
            gain = current_dark - after
            total_gain += gain
            current_dark = after
            if not should_strike_again(prev_gain, gain, on_drill):
                break
            prev_gain = gain

    log.info(
        "Darkrun: targeted %d drill(s), cast %d Lightning(s), gained ~%d dark (mode=%s)",
        targeted,
        cast,
        total_gain,
        "adaptive" if per_drill == 0 else per_drill,
    )
    return DrillStrikeSummary(
        drills_targeted=targeted,
        spells_cast=cast,
        dark_gained=total_gain,
        stopped_early=stopped_early,
    )
