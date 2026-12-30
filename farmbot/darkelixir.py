"""Colour-and-shape scoring for enemy Dark Elixir Storages and Drills.

Ported from upstream ``BilinP/COCFARM`` commit ``73888d8`` as a pure helper
module: template matching runs at a relaxed likeness bar (``LOW_LIKENESS``)
and each hit is rescored by comparing the mean BGR colour of its central body
crop (``BODY``) against the matched template's body crop. Colours within
``NEAR_COLOUR`` pay no penalty; farther colours lose ``COLOUR_COST`` per unit
distance and candidates past ``FAR_COLOUR`` are rejected.

If no template folder is present in the library, every lookup returns ``None``
or ``[]`` cleanly without raising.
"""

from __future__ import annotations

import math
from dataclasses import dataclass
from typing import TYPE_CHECKING

import numpy as np

if TYPE_CHECKING:
    from farmbot.vision import Vision

# Upstream map-diamond geometry (matches farmbot.tasks.attack.DIAMOND_*).
MIDDLE_Y = 0.449
HALF_HEIGHT = 0.436

# Upstream colour+shape scoring parameters (BilinP/COCFARM 73888d8).
LOW_LIKENESS = 0.56
NEAR_COLOUR = 15.0
COLOUR_COST = 0.006
FAR_COLOUR = 45.0
BODY: tuple[float, float, float, float] = (0.45, 0.75, 0.25, 0.75)  # (y0, y1, x0, x1) shares

APART = 0.6  # matches nearer than this share of max(w, h) are the same building
DEFAULT_THRESHOLD = 0.70

STORAGES = "buildings/dark_storage"
DRILLS = "buildings/dark_drill"


@dataclass(frozen=True)
class Hit:
    """A scored Dark Elixir building match."""

    kind: str  # "storage" or "drill"
    name: str
    x: int
    y: int
    w: int
    h: int
    likeness: float
    colour_distance: float
    score: float

    @property
    def point(self) -> tuple[int, int]:
        return (self.x, self.y)


def body_patch(image: np.ndarray, body: tuple[float, float, float, float] = BODY) -> np.ndarray:
    """Return the central body slice ``(y0, y1, x0, x1)`` as shares of ``image``."""
    if image is None or image.size == 0 or image.ndim < 2:
        return np.empty((0, 0, 3), dtype=np.uint8)
    h, w = image.shape[:2]
    y0_s, y1_s, x0_s, x1_s = body
    y0 = max(0, min(h, round(h * y0_s)))
    y1 = max(y0, min(h, round(h * y1_s)))
    x0 = max(0, min(w, round(w * x0_s)))
    x1 = max(x0, min(w, round(w * x1_s)))
    return image[y0:y1, x0:x1]


def mean_colour(patch: np.ndarray) -> np.ndarray | None:
    """Mean BGR colour of opaque pixels in ``patch``, or ``None`` if empty."""
    if patch is None or patch.size == 0:
        return None
    if patch.ndim == 2:
        val = float(patch.mean())
        return np.array([val, val, val], dtype=np.float64)
    if patch.shape[2] == 4:
        mask = patch[..., 3] > 0
        if not np.any(mask):
            return None
        pixels = patch[..., :3][mask]
        return pixels.mean(axis=0, dtype=np.float64)
    return patch[..., :3].reshape(-1, 3).mean(axis=0, dtype=np.float64)


def colour_distance(patch_a: np.ndarray, patch_b: np.ndarray) -> float | None:
    """Euclidean BGR distance between two patches' mean colours, or ``None``."""
    col_a = mean_colour(patch_a)
    col_b = mean_colour(patch_b)
    if col_a is None or col_b is None:
        return None
    diff = col_a - col_b
    return float(math.sqrt(float(np.dot(diff, diff))))


def score_match(
    likeness: float,
    distance: float,
    *,
    low_likeness: float = LOW_LIKENESS,
    near_colour: float = NEAR_COLOUR,
    colour_cost: float = COLOUR_COST,
    far_colour: float = FAR_COLOUR,
) -> float | None:
    """Combine template likeness with body-colour distance; ``None`` when rejected."""
    if likeness < low_likeness or distance > far_colour:
        return None
    excess = max(0.0, distance - near_colour)
    return float(likeness - excess * colour_cost)


def in_diamond(point: tuple[int, int], size: tuple[int, int], margin: float = 1.0) -> bool:
    """Whether ``point`` sits inside the zoomed-out battle map diamond."""
    width, height = size
    if width <= 0 or height <= 0:
        return False
    middle_x = 0.5 * width - 1.0
    middle_y = MIDDLE_Y * height
    half_h = HALF_HEIGHT * height
    half_w = half_h * 4.0 / 3.0
    if half_h <= 0 or half_w <= 0:
        return False
    out = abs(point[0] - middle_x) / half_w + abs(point[1] - middle_y) / half_h
    return out <= margin


def _crop_match(screen: np.ndarray, x: int, y: int, w: int, h: int) -> np.ndarray:
    sh, sw = screen.shape[:2]
    x0 = max(0, x - w // 2)
    y0 = max(0, y - h // 2)
    x1 = min(sw, x0 + w)
    y1 = min(sh, y0 + h)
    return screen[y0:y1, x0:x1]


def find(
    vision: Vision | None,
    screen: np.ndarray | None,
    name: str,
    *,
    kind: str = "storage",
    threshold: float = DEFAULT_THRESHOLD,
    low_likeness: float = LOW_LIKENESS,
    near_colour: float = NEAR_COLOUR,
    colour_cost: float = COLOUR_COST,
    far_colour: float = FAR_COLOUR,
    body: tuple[float, float, float, float] = BODY,
    diamond_only: bool = True,
) -> list[Hit]:
    """Find and colour-rescore Dark Elixir buildings matching ``name``."""
    if vision is None or screen is None or screen.size == 0 or not vision.library.has(name):
        return []
    templates = dict(vision.library.get(name))
    if not templates:
        return []
    size = (screen.shape[1], screen.shape[0])
    candidates: list[Hit] = []
    for match in vision.find_all(screen, name, threshold=low_likeness):
        if diamond_only and not in_diamond((match.x, match.y), size):
            continue
        template = templates.get(match.name)
        if template is None:
            continue
        roi = _crop_match(screen, match.x, match.y, match.w, match.h)
        dist = colour_distance(body_patch(roi, body), body_patch(template, body))
        if dist is None:
            continue
        combined = score_match(
            match.score,
            dist,
            low_likeness=low_likeness,
            near_colour=near_colour,
            colour_cost=colour_cost,
            far_colour=far_colour,
        )
        if combined is None or combined < threshold:
            continue
        candidates.append(
            Hit(
                kind=kind,
                name=match.name,
                x=match.x,
                y=match.y,
                w=match.w,
                h=match.h,
                likeness=float(match.score),
                colour_distance=dist,
                score=combined,
            )
        )
    candidates.sort(key=lambda h: -h.score)
    kept: list[Hit] = []
    for hit in candidates:
        reach = APART * max(hit.w, hit.h)
        if all(abs(hit.x - k.x) > reach or abs(hit.y - k.y) > reach for k in kept):
            kept.append(hit)
    return kept


def find_storage(
    vision: Vision | None,
    screen: np.ndarray | None,
    name: str = STORAGES,
    **kwargs,
) -> Hit | None:
    """Best Dark Elixir Storage hit on ``screen``, or ``None``."""
    hits = find(vision, screen, name, kind="storage", **kwargs)
    return hits[0] if hits else None


def find_drills(
    vision: Vision | None,
    screen: np.ndarray | None,
    name: str = DRILLS,
    **kwargs,
) -> list[Hit]:
    """All Dark Elixir Drill hits on ``screen`` (empty when templates are absent)."""
    return find(vision, screen, name, kind="drill", **kwargs)


def find_all(
    vision: Vision | None,
    screen: np.ndarray | None,
    *,
    storage_name: str = STORAGES,
    drill_name: str = DRILLS,
    **kwargs,
) -> list[Hit]:
    """Combined Dark Elixir Storage and Drill hits, best score first."""
    hits = find(vision, screen, storage_name, kind="storage", **kwargs)
    hits.extend(find(vision, screen, drill_name, kind="drill", **kwargs))
    hits.sort(key=lambda h: -h.score)
    return hits
