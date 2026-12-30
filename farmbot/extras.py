"""Atomic read/write helpers for per-instance ``extras.json``.

Schema matches C# ``CocAutoplay.Core.AccountExtras`` (snake_case UTF-8 JSON):
- Top-level: ``updated_at``, ``source``, ``player_tag``, ``xp_level``, ``clan_name``,
  ``war_stars``, ``league``, ``gems``, ``raid_medals``, ``league_medals``,
  ``ranked_medals``, ``ranked_medals_cap``, ``fancy_currency``, ``fancy_currency_cap``,
  ``shiny_ore``, ``glowy_ore``, ``starry_ore``, ``builder_base``, ``helpers``,
  ``alerts``, ``magic_items_full``.
- ``builder_base``: ``bh_level``, ``builders_free``, ``builders_total``, ``lab_free``,
  ``lab_total``, ``gold``, ``elixir``, ``trophies``, ``league``, ``star_bonus_earned``,
  ``star_bonus_total``, ``clock_tower_free``.
- ``helpers``: list of ``{name, status, detail}``.
- ``alerts``: list of ``{severity, title, detail}``.
- ``magic_items_full``: list of strings.
"""

from __future__ import annotations

import json
import os
import tempfile
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

EXTRAS_FILE = "extras.json"

SCHEMA_KEYS: tuple[str, ...] = (
    "updated_at",
    "source",
    "player_tag",
    "xp_level",
    "clan_name",
    "war_stars",
    "league",
    "gems",
    "raid_medals",
    "league_medals",
    "ranked_medals",
    "ranked_medals_cap",
    "fancy_currency",
    "fancy_currency_cap",
    "shiny_ore",
    "glowy_ore",
    "starry_ore",
    "builder_base",
    "helpers",
    "alerts",
    "magic_items_full",
)

BUILDER_BASE_KEYS: tuple[str, ...] = (
    "bh_level",
    "builders_free",
    "builders_total",
    "lab_free",
    "lab_total",
    "gold",
    "elixir",
    "trophies",
    "league",
    "star_bonus_earned",
    "star_bonus_total",
    "clock_tower_free",
)


def write_extras(instance_dir: Path, payload: dict[str, Any]) -> Path:
    """Atomically write ``extras.json`` inside ``instance_dir`` as UTF-8 JSON.

    Adds an ISO-8601 UTC ``updated_at`` timestamp when omitted or empty, without
    mutating ``payload``. Writes to a temporary file in the same directory and
    swaps it into place via ``os.replace``.
    """
    if not isinstance(payload, dict):
        raise TypeError(f"extras payload must be a dict, got {type(payload).__name__}")
    folder = Path(instance_dir)
    folder.mkdir(parents=True, exist_ok=True)
    target = folder / EXTRAS_FILE

    data = dict(payload)
    if not data.get("updated_at"):
        data["updated_at"] = datetime.now(UTC).isoformat()
    encoded = json.dumps(data, ensure_ascii=False, indent=2) + "\n"

    temp_path: Path | None = None
    try:
        with tempfile.NamedTemporaryFile(
            mode="w",
            encoding="utf-8",
            newline="\n",
            dir=folder,
            prefix=".extras.",
            suffix=".tmp",
            delete=False,
        ) as fh:
            temp_path = Path(fh.name)
            fh.write(encoded)
            fh.flush()
            os.fsync(fh.fileno())
        os.replace(temp_path, target)
    except BaseException:
        if temp_path is not None:
            temp_path.unlink(missing_ok=True)
        raise
    return target


def read_extras(instance_dir: Path) -> dict[str, Any] | None:
    """Read ``extras.json`` from ``instance_dir``; return ``None`` if absent or invalid."""
    path = Path(instance_dir) / EXTRAS_FILE
    if not path.is_file():
        return None
    try:
        parsed = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, UnicodeDecodeError, ValueError):
        return None
    return parsed if isinstance(parsed, dict) else None
