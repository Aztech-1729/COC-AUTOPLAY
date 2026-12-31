"""Safe duplicate-profile detection and reversible tag-based merging.

Adapted from BilinP/COCFARM ``43a41e51`` for COC-AUTOPLAY's ``Profiles`` layout:
only groups profiles whose exact player tag (from ``identity.player_tag``) matches
and backs up every touched TOML/JSON/PNG plus affected ``history.db`` account rows
under ``profiles/merged/<timestamp>/merge.json`` so :func:`undo` restores them cleanly.
"""

from __future__ import annotations

import json
import logging
import shutil
import sqlite3
from datetime import datetime
from pathlib import Path
from collections.abc import Mapping

from farmbot import identity
from farmbot.accounts import Profiles

log = logging.getLogger(__name__)

MERGED = "merged"
MANIFEST = "merge.json"
OTHERS, KEPT = "others", "kept"


def groups_by_tag(tags: Mapping[str, str], used_at: Mapping[str, float] | None = None) -> list[list[str]]:
    """Group profile names sharing the exact same normalized ``#TAG`` (most recently used first)."""
    order = sorted(tags.keys(), key=lambda n: (used_at or {}).get(n, 0.0), reverse=True)
    found: dict[str, list[str]] = {}
    for name in order:
        tag = identity.player_tag(tags.get(name, ""))
        if tag:
            found.setdefault(tag, []).append(name)
    return [names for names in found.values() if len(names) > 1]


def _profile_files(profiles: Profiles, name: str) -> list[Path]:
    return [
        profiles.path(name),
        profiles.picture_path(name),
        profiles.village_path(name),
        profiles.army_path(name),
    ]


def _new_folder(profiles: Profiles) -> Path:
    stamp, n = f"{datetime.now():%Y-%m-%d %H%M%S}", 1
    while True:
        folder = profiles.folder / MERGED / (stamp if n == 1 else f"{stamp} {n}")
        try:
            folder.mkdir(parents=True)
            return folder
        except FileExistsError:
            n += 1


def _history_ids(db_path: Path, accounts: list[str]) -> list[int]:
    if not db_path.is_file() or not accounts:
        return []
    marks = ",".join("?" for _ in accounts)
    with sqlite3.connect(db_path) as conn:
        try:
            rows = conn.execute(f"SELECT rowid FROM battles WHERE account IN ({marks})", accounts).fetchall()
            return [int(r[0]) for r in rows]
        except sqlite3.OperationalError:
            return []


def _rename_history(db_path: Path, old_names: list[str], target: str) -> None:
    if not db_path.is_file() or not old_names:
        return
    marks = ",".join("?" for _ in old_names)
    with sqlite3.connect(db_path) as conn:
        try:
            conn.execute(f"UPDATE battles SET account = ? WHERE account IN ({marks})", [target, *old_names])
            conn.commit()
        except sqlite3.OperationalError:
            pass


def _restore_history(db_path: Path, row_map: Mapping[str, list[int]]) -> None:
    if not db_path.is_file():
        return
    with sqlite3.connect(db_path) as conn:
        try:
            for orig_name, ids in row_map.items():
                if not ids:
                    continue
                marks = ",".join("?" for _ in ids)
                conn.execute(f"UPDATE battles SET account = ? WHERE rowid IN ({marks})", [orig_name, *ids])
            conn.commit()
        except sqlite3.OperationalError:
            pass


def merge_profiles(
    profiles: Profiles,
    keep: str,
    others: list[str],
    tags: Mapping[str, str],
    histories: list[Path] | None = None,
) -> Path:
    """Merge duplicate profiles ``others`` into ``keep`` after verifying identical exact ``#TAG``."""
    tag = identity.player_tag(tags.get(keep, ""))
    if not others or keep in others or not tag or any(identity.player_tag(tags.get(n, "")) != tag for n in others):
        raise ValueError("these profiles aren't one account")
    histories = list(histories or [])
    folder = _new_folder(profiles)
    row_backups: dict[str, dict[str, list[int]]] = {}
    try:
        (folder / KEPT).mkdir(exist_ok=True)
        (folder / OTHERS).mkdir(exist_ok=True)
        for path in _profile_files(profiles, keep):
            if path.exists():
                shutil.copy2(path, folder / KEPT / path.name)
        for other in others:
            odir = folder / OTHERS / other
            odir.mkdir(parents=True, exist_ok=True)
            for path in _profile_files(profiles, other):
                if path.exists():
                    shutil.copy2(path, odir / path.name)
        for db in histories:
            row_backups[str(db)] = {other: _history_ids(db, [other]) for other in others}
        manifest = {
            "keep": keep,
            "others": others,
            "tag": tag,
            "histories": row_backups,
        }
        (folder / MANIFEST).write_text(json.dumps(manifest, indent=2, ensure_ascii=False), encoding="utf-8")
    except OSError:
        shutil.rmtree(folder, ignore_errors=True)
        raise

    try:
        for db in histories:
            _rename_history(db, others, keep)
        # Hand over any missing non-image artifacts (e.g., village export or army) to keep.
        for other in others:
            for theirs, ours in zip(_profile_files(profiles, other), _profile_files(profiles, keep)):
                if theirs.exists() and not ours.exists() and ours.suffix != ".png":
                    shutil.copy2(theirs, ours)
        for other in others:
            profiles.delete(other)
    except OSError:
        undo(profiles, folder)
        raise
    log.info("Merged profiles %s into %s (%s); backup in %s", ", ".join(others), keep, tag, folder)
    return folder


def undo(profiles: Profiles, folder: Path) -> list[str]:
    """Restore profiles merged into ``folder`` and roll back ``battles.account`` rows."""
    manifest = json.loads((folder / MANIFEST).read_text(encoding="utf-8"))
    others: list[str] = list(manifest.get("others") or [])
    if not others:
        raise ValueError("merge manifest has no profiles to restore")
    taken = {n.lower() for n in profiles.names()} & {n.lower() for n in others}
    if taken:
        raise ValueError(f"profile already exists: {', '.join(n for n in others if n.lower() in taken)}")
    keep = manifest["keep"]
    for path in (folder / KEPT).iterdir():
        if path.is_file():
            shutil.copy2(path, profiles.folder / path.name)
    for other in others:
        odir = folder / OTHERS / other
        if odir.is_dir():
            for path in odir.iterdir():
                if path.is_file():
                    shutil.copy2(path, profiles.folder / path.name)
    for db_str, row_map in (manifest.get("histories") or {}).items():
        _restore_history(Path(db_str), row_map)
    shutil.rmtree(folder, ignore_errors=True)
    log.info("Merge undone: restored %s (kept %s)", ", ".join(others), keep)
    return others
