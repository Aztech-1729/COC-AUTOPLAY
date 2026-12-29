"""Compact rolling event context and SQLite-backed history recall.

Follows the MiniSkydive split between:
- a small, thread-safe in-memory ring buffer (:class:`RollingContext`) suitable
  for attaching to short VLM/advisor prompts; and
- durable raw history in SQLite WAL mode (:class:`HistoryStore`) queried only
  on demand via parameterized filters.

Zero third-party dependencies (stdlib ``sqlite3`` + ``collections.deque`` only).
"""

from __future__ import annotations

import json
import logging
import sqlite3
import threading
import time
from collections import deque
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

log = logging.getLogger(__name__)

_DEFAULT_ROLLING_LEN = 16
_DEFAULT_LIMIT = 50
_MAX_LIMIT = 1000
_MAX_COMPACT_MSG = 200
_SECONDS_PER_DAY = 86400.0
_BUSY_TIMEOUT_MS = 5000
_CONNECT_TIMEOUT_S = 30.0

_SCHEMA_SQL = """
CREATE TABLE IF NOT EXISTS events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    ts REAL NOT NULL,
    farm TEXT NOT NULL DEFAULT '',
    account TEXT NOT NULL DEFAULT '',
    kind TEXT NOT NULL DEFAULT 'event',
    screen TEXT NOT NULL DEFAULT '',
    message TEXT NOT NULL DEFAULT '',
    meta TEXT NOT NULL DEFAULT '{}',
    frame_path TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS idx_events_ts ON events(ts);
CREATE INDEX IF NOT EXISTS idx_events_farm ON events(farm);
CREATE INDEX IF NOT EXISTS idx_events_kind ON events(kind);

CREATE TABLE IF NOT EXISTS battles (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    ts REAL NOT NULL,
    farm TEXT NOT NULL DEFAULT '',
    account TEXT NOT NULL DEFAULT '',
    gold INTEGER NOT NULL DEFAULT 0,
    elixir INTEGER NOT NULL DEFAULT 0,
    dark INTEGER NOT NULL DEFAULT 0,
    stars INTEGER,
    damage REAL,
    duration_s REAL,
    strategy_arm TEXT NOT NULL DEFAULT '',
    result TEXT NOT NULL DEFAULT '',
    notes TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS idx_battles_ts ON battles(ts);
CREATE INDEX IF NOT EXISTS idx_battles_farm ON battles(farm);
"""


def _safe_repr(value: Any) -> str:
    try:
        return repr(value)
    except Exception:
        return f"<unprintable {type(value).__name__}>"


def _serialize_meta(meta: Any) -> str:
    """Serialize arbitrary metadata to valid JSON text without ever crashing."""
    if meta is None:
        return "{}"
    try:
        return json.dumps(meta, default=str, ensure_ascii=False, separators=(",", ":"))
    except Exception as exc:
        log.debug("falling back to safe metadata stringification (%s)", type(exc).__name__)
        fallback = {"_unserializable": _safe_repr(meta), "_type": type(meta).__name__}
        return json.dumps(fallback, ensure_ascii=False, separators=(",", ":"))


def _deserialize_meta(raw: str | None) -> dict[str, Any]:
    """Parse stored JSON metadata back into a dict without crashing."""
    if not raw:
        return {}
    try:
        parsed = json.loads(raw)
    except (TypeError, ValueError):
        return {"_raw": str(raw)}
    if isinstance(parsed, dict):
        return parsed
    return {"_value": parsed}


def _copy_meta(meta: Any) -> dict[str, Any]:
    if isinstance(meta, dict):
        return dict(meta)
    return _deserialize_meta(_serialize_meta(meta))


def _escape_like(text: str) -> str:
    return text.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")


def _clamp_limit(limit: int) -> int:
    return max(0, min(int(limit), _MAX_LIMIT))


def _clean_inline(text: str, *, max_len: int | None = None) -> str:
    collapsed = " ".join(str(text).split())
    if max_len is not None and len(collapsed) > max_len:
        return collapsed[: max_len - 3] + "..."
    return collapsed


def _format_ts(ts: float) -> str:
    try:
        return datetime.fromtimestamp(ts, tz=UTC).strftime("%H:%M:%S")
    except (OverflowError, OSError, TypeError, ValueError):
        return "--:--:--"


@dataclass
class HistoryEvent:
    """A single recorded bot event."""

    id: int | None = None
    ts: float = field(default_factory=time.time)
    farm: str = ""
    account: str = ""
    kind: str = "event"
    screen: str = ""
    message: str = ""
    meta: dict[str, Any] = field(default_factory=dict)
    frame_path: str = ""

    def to_dict(self) -> dict[str, Any]:
        """Return a JSON-friendly shallow-copied dict representation."""
        return {
            "id": self.id,
            "ts": self.ts,
            "farm": self.farm,
            "account": self.account,
            "kind": self.kind,
            "screen": self.screen,
            "message": self.message,
            "meta": _copy_meta(self.meta),
            "frame_path": self.frame_path,
        }


class RollingContext:
    """Thread-safe bounded ring buffer holding the most recent events."""

    def __init__(self, maxlen: int = _DEFAULT_ROLLING_LEN) -> None:
        if maxlen < 0:
            raise ValueError("maxlen must be non-negative")
        self._maxlen = int(maxlen)
        self._events: deque[HistoryEvent] = deque(maxlen=self._maxlen)
        self._lock = threading.Lock()

    @property
    def maxlen(self) -> int:
        return self._maxlen

    def __len__(self) -> int:
        with self._lock:
            return len(self._events)

    def push(self, event: HistoryEvent) -> None:
        """Append ``event`` (evicting the oldest item when at capacity)."""
        copy = HistoryEvent(
            id=event.id,
            ts=event.ts,
            farm=event.farm,
            account=event.account,
            kind=event.kind,
            screen=event.screen,
            message=event.message,
            meta=_copy_meta(event.meta),
            frame_path=event.frame_path,
        )
        with self._lock:
            self._events.append(copy)

    def snapshot(self, limit: int | None = None) -> list[dict[str, Any]]:
        """Return buffered events oldest-to-newest (optionally capped to newest ``limit``)."""
        with self._lock:
            if limit is not None:
                if limit <= 0:
                    return []
                items = list(self._events)[-int(limit) :]
            else:
                items = list(self._events)
        return [ev.to_dict() for ev in items]

    def format_compact(self, limit: int | None = None) -> str:
        """Render buffered events as concise one-line text for advisor prompts."""
        rows = self.snapshot(limit=limit)
        lines: list[str] = []
        for row in rows:
            parts = [f"[{_format_ts(row['ts'])}]"]
            farm = _clean_inline(row["farm"])
            account = _clean_inline(row["account"])
            if farm and account:
                parts.append(f"{farm}/{account}")
            elif farm or account:
                parts.append(farm or account)
            kind = _clean_inline(row["kind"]) or "event"
            parts.append(kind)
            screen = _clean_inline(row["screen"])
            if screen:
                parts.append(f"@{screen}")
            line = " ".join(parts)
            msg = _clean_inline(row["message"], max_len=_MAX_COMPACT_MSG)
            if msg:
                line = f"{line}: {msg}"
            lines.append(line)
        return "\n".join(lines)

    def clear(self) -> None:
        """Drop all buffered events."""
        with self._lock:
            self._events.clear()


class HistoryStore:
    """Thread-safe SQLite WAL store for events and battles plus a rolling window."""

    def __init__(self, db_path: str | Path, *, rolling_len: int = _DEFAULT_ROLLING_LEN) -> None:
        if isinstance(db_path, str) and db_path == ":memory:":
            target = ":memory:"
            self.db_path: str | Path = ":memory:"
        else:
            path = Path(db_path)
            path.parent.mkdir(parents=True, exist_ok=True)
            target = str(path)
            self.db_path = path

        self.rolling = RollingContext(maxlen=rolling_len)
        self._lock = threading.Lock()
        self._closed = False
        self._conn = sqlite3.connect(target, check_same_thread=False, timeout=_CONNECT_TIMEOUT_S)
        self._conn.row_factory = sqlite3.Row
        try:
            with self._lock:
                self._conn.execute("PRAGMA journal_mode=WAL")
                self._conn.execute("PRAGMA synchronous=NORMAL")
                self._conn.execute(f"PRAGMA busy_timeout={_BUSY_TIMEOUT_MS}")
                self._conn.executescript(_SCHEMA_SQL)
                self._conn.commit()
        except Exception:
            self._conn.close()
            raise

    def __enter__(self) -> HistoryStore:
        return self

    def __exit__(self, *_: object) -> None:
        self.close()

    def close(self) -> None:
        """Close the underlying SQLite connection (idempotent)."""
        with self._lock:
            if not self._closed:
                self._closed = True
                self._conn.close()

    def _ensure_open(self) -> None:
        if self._closed:
            raise RuntimeError("HistoryStore is closed")

    def record_event(
        self,
        kind: str = "event",
        message: str = "",
        *,
        farm: str = "",
        account: str = "",
        screen: str = "",
        meta: Any = None,
        frame_path: str = "",
        ts: float | None = None,
    ) -> int:
        """Persist an event row, push it onto ``self.rolling``, and return its row id."""
        event_ts = time.time() if ts is None else float(ts)
        farm_s = str(farm or "")
        account_s = str(account or "")
        kind_s = str(kind or "event")
        screen_s = str(screen or "")
        message_s = str(message or "")
        frame_s = str(frame_path or "")
        meta_json = _serialize_meta(meta)
        meta_clean = _deserialize_meta(meta_json)

        with self._lock:
            self._ensure_open()
            cur = self._conn.execute(
                """
                INSERT INTO events (ts, farm, account, kind, screen, message, meta, frame_path)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?)
                """,
                (event_ts, farm_s, account_s, kind_s, screen_s, message_s, meta_json, frame_s),
            )
            self._conn.commit()
            event_id = int(cur.lastrowid) if cur.lastrowid is not None else 0
            event = HistoryEvent(
                id=event_id,
                ts=event_ts,
                farm=farm_s,
                account=account_s,
                kind=kind_s,
                screen=screen_s,
                message=message_s,
                meta=meta_clean,
                frame_path=frame_s,
            )
            # Lock order is always HistoryStore._lock -> RollingContext._lock.
            self.rolling.push(event)
            return event_id

    def record_battle(
        self,
        farm: str = "",
        account: str = "",
        gold: int = 0,
        elixir: int = 0,
        dark: int = 0,
        stars: int | None = None,
        damage: float | None = None,
        duration_s: float | None = None,
        strategy_arm: str = "",
        result: str = "",
        notes: str = "",
        ts: float | None = None,
    ) -> int:
        """Persist a battle outcome row and return its row id."""
        battle_ts = time.time() if ts is None else float(ts)
        stars_val = None if stars is None else int(stars)
        damage_val = None if damage is None else float(damage)
        duration_val = None if duration_s is None else float(duration_s)

        with self._lock:
            self._ensure_open()
            cur = self._conn.execute(
                """
                INSERT INTO battles (
                    ts, farm, account, gold, elixir, dark,
                    stars, damage, duration_s, strategy_arm, result, notes
                )
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                (
                    battle_ts,
                    str(farm or ""),
                    str(account or ""),
                    int(gold),
                    int(elixir),
                    int(dark),
                    stars_val,
                    damage_val,
                    duration_val,
                    str(strategy_arm or ""),
                    str(result or ""),
                    str(notes or ""),
                ),
            )
            self._conn.commit()
            return int(cur.lastrowid) if cur.lastrowid is not None else 0

    def recall_history(
        self,
        *,
        query: str | None = None,
        farm: str | None = None,
        kind: str | None = None,
        since: float | None = None,
        until: float | None = None,
        limit: int = _DEFAULT_LIMIT,
    ) -> list[dict[str, Any]]:
        """Return newest-first events matching parameterized filters."""
        max_rows = _clamp_limit(limit)
        if max_rows == 0:
            return []

        clauses: list[str] = []
        params: list[Any] = []
        if query:
            pattern = f"%{_escape_like(str(query))}%"
            clauses.append(
                "(message LIKE ? ESCAPE '\\' OR screen LIKE ? ESCAPE '\\' "
                "OR kind LIKE ? ESCAPE '\\' OR account LIKE ? ESCAPE '\\' "
                "OR meta LIKE ? ESCAPE '\\')"
            )
            params.extend([pattern] * 5)
        if farm:
            clauses.append("farm = ?")
            params.append(str(farm))
        if kind:
            clauses.append("kind = ?")
            params.append(str(kind))
        if since is not None:
            clauses.append("ts >= ?")
            params.append(float(since))
        if until is not None:
            clauses.append("ts <= ?")
            params.append(float(until))

        where = f"WHERE {' AND '.join(clauses)}" if clauses else ""
        sql = (
            "SELECT id, ts, farm, account, kind, screen, message, meta, frame_path "
            f"FROM events {where} ORDER BY ts DESC, id DESC LIMIT ?"
        )
        params.append(max_rows)

        with self._lock:
            self._ensure_open()
            rows = self._conn.execute(sql, params).fetchall()

        return [
            {
                "id": row["id"],
                "ts": row["ts"],
                "farm": row["farm"],
                "account": row["account"],
                "kind": row["kind"],
                "screen": row["screen"],
                "message": row["message"],
                "meta": _deserialize_meta(row["meta"]),
                "frame_path": row["frame_path"],
            }
            for row in rows
        ]

    def recall_battles(
        self,
        *,
        farm: str | None = None,
        since: float | None = None,
        limit: int = _DEFAULT_LIMIT,
    ) -> list[dict[str, Any]]:
        """Return newest-first battles matching parameterized filters."""
        max_rows = _clamp_limit(limit)
        if max_rows == 0:
            return []

        clauses: list[str] = []
        params: list[Any] = []
        if farm:
            clauses.append("farm = ?")
            params.append(str(farm))
        if since is not None:
            clauses.append("ts >= ?")
            params.append(float(since))

        where = f"WHERE {' AND '.join(clauses)}" if clauses else ""
        sql = (
            "SELECT id, ts, farm, account, gold, elixir, dark, "
            "stars, damage, duration_s, strategy_arm, result, notes "
            f"FROM battles {where} ORDER BY ts DESC, id DESC LIMIT ?"
        )
        params.append(max_rows)

        with self._lock:
            self._ensure_open()
            rows = self._conn.execute(sql, params).fetchall()

        return [dict(row) for row in rows]

    def summary(
        self,
        *,
        farm: str | None = None,
        since: float | None = None,
    ) -> dict[str, Any]:
        """Aggregate event counts and battle stats for optional ``farm`` / ``since`` filters."""
        clauses: list[str] = []
        params: list[Any] = []
        if farm:
            clauses.append("farm = ?")
            params.append(str(farm))
        if since is not None:
            clauses.append("ts >= ?")
            params.append(float(since))
        where = f"WHERE {' AND '.join(clauses)}" if clauses else ""

        with self._lock:
            self._ensure_open()
            kind_rows = self._conn.execute(
                f"SELECT kind, COUNT(*) AS n FROM events {where} GROUP BY kind",
                params,
            ).fetchall()
            battle_row = self._conn.execute(
                f"""
                SELECT
                    COUNT(*) AS battles,
                    COALESCE(SUM(gold), 0) AS gold,
                    COALESCE(SUM(elixir), 0) AS elixir,
                    COALESCE(SUM(dark), 0) AS dark,
                    COALESCE(SUM(CASE
                        WHEN stars >= 1 OR (stars IS NULL AND LOWER(result) = 'win') THEN 1
                        ELSE 0
                    END), 0) AS wins,
                    COALESCE(SUM(CASE
                        WHEN stars = 0 OR (stars IS NULL AND LOWER(result) = 'loss') THEN 1
                        ELSE 0
                    END), 0) AS losses,
                    AVG(stars) AS avg_stars,
                    AVG(damage) AS avg_damage,
                    AVG(duration_s) AS avg_duration_s,
                    AVG(gold) AS avg_gold,
                    AVG(elixir) AS avg_elixir,
                    AVG(dark) AS avg_dark
                FROM battles {where}
                """,
                params,
            ).fetchone()

        events_by_kind = {str(r["kind"]): int(r["n"]) for r in kind_rows}
        event_total = sum(events_by_kind.values())
        battles = int(battle_row["battles"]) if battle_row else 0

        def _opt_round(value: Any) -> float | None:
            return None if value is None else round(float(value), 2)

        return {
            "farm": farm,
            "since": since,
            "events": event_total,
            "events_by_kind": events_by_kind,
            "battles": battles,
            "wins": int(battle_row["wins"]) if battle_row else 0,
            "losses": int(battle_row["losses"]) if battle_row else 0,
            "gold": int(battle_row["gold"]) if battle_row else 0,
            "elixir": int(battle_row["elixir"]) if battle_row else 0,
            "dark": int(battle_row["dark"]) if battle_row else 0,
            "avg_stars": _opt_round(battle_row["avg_stars"]) if battle_row else None,
            "avg_damage": _opt_round(battle_row["avg_damage"]) if battle_row else None,
            "avg_duration_s": _opt_round(battle_row["avg_duration_s"]) if battle_row else None,
            "avg_gold": round(float(battle_row["avg_gold"]), 2) if battles and battle_row["avg_gold"] is not None else 0.0,
            "avg_elixir": round(float(battle_row["avg_elixir"]), 2) if battles and battle_row["avg_elixir"] is not None else 0.0,
            "avg_dark": round(float(battle_row["avg_dark"]), 2) if battles and battle_row["avg_dark"] is not None else 0.0,
        }

    def prune(self, *, keep_days: float = 30) -> int:
        """Delete event and battle rows older than ``keep_days``; return total deleted."""
        days = float(keep_days)
        if days < 0:
            raise ValueError("keep_days must be non-negative")
        cutoff = time.time() - (days * _SECONDS_PER_DAY)

        with self._lock:
            self._ensure_open()
            cur_events = self._conn.execute("DELETE FROM events WHERE ts < ?", (cutoff,))
            cur_battles = self._conn.execute("DELETE FROM battles WHERE ts < ?", (cutoff,))
            self._conn.commit()
            deleted_events = max(0, cur_events.rowcount)
            deleted_battles = max(0, cur_battles.rowcount)
        return deleted_events + deleted_battles
