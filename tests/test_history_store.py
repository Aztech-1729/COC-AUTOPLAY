"""Unit tests for compact rolling context and SQLite history recall."""

from __future__ import annotations

import threading
import time
from datetime import UTC, datetime
from pathlib import Path

import pytest

from farmbot.history_store import HistoryEvent, HistoryStore, RollingContext


class _BadStr:
    def __str__(self) -> str:
        raise RuntimeError("boom")


def test_rolling_context_eviction_and_snapshot_limit():
    rolling = RollingContext(maxlen=16)
    for i in range(25):
        rolling.push(
            HistoryEvent(
                id=i + 1,
                ts=1_700_000_000 + i,
                farm="farm1",
                account="main",
                kind="tick",
                screen="home",
                message=f"event-{i}",
                meta={"idx": i},
            )
        )

    assert len(rolling) == 16
    snap = rolling.snapshot()
    assert [row["message"] for row in snap] == [f"event-{i}" for i in range(9, 25)]

    tail = rolling.snapshot(limit=3)
    assert [row["message"] for row in tail] == ["event-22", "event-23", "event-24"]
    assert rolling.snapshot(limit=0) == []

    # Mutating a snapshot dict must not corrupt the buffered event.
    tail[0]["meta"]["idx"] = -999
    assert rolling.snapshot(limit=3)[0]["meta"]["idx"] == 22

    rolling.clear()
    assert len(rolling) == 0
    assert rolling.snapshot() == []
    assert rolling.format_compact() == ""


def test_rolling_context_format_compact_handles_newlines_and_long_text():
    rolling = RollingContext(maxlen=4)
    rolling.push(
        HistoryEvent(
            id=1,
            ts=1_700_000_000,
            farm="farmA",
            account="alt",
            kind="popup",
            screen="battle",
            message="line1\nline2\t" + ("x" * 300),
        )
    )
    text = rolling.format_compact()
    assert "\n" not in text
    assert "farmA/alt" in text
    assert "popup" in text
    assert "@battle" in text
    assert text.endswith("...")
    assert len(text) < 280


def test_sqlite_wal_and_persistence_across_reopen(tmp_path: Path):
    db = tmp_path / "nested" / "history.db"
    with HistoryStore(db, rolling_len=16) as store:
        mode = store._conn.execute("PRAGMA journal_mode").fetchone()[0]
        assert str(mode).lower() == "wal"

        for i in range(20):
            store.record_event(
                "popup" if i % 2 == 0 else "attack",
                f"msg-{i}",
                farm="farm1" if i < 12 else "farm2",
                account="accA",
                screen="home",
                meta={"seq": i},
                frame_path=f"frames/{i}.png",
                ts=1_700_000_000 + i,
            )

        # Rolling window evicted the first 4 events.
        assert len(store.rolling) == 16
        assert store.rolling.snapshot()[0]["message"] == "msg-4"
        assert store.rolling.snapshot()[-1]["message"] == "msg-19"

    # Reopen and verify all 20 rows survived in SQLite.
    with HistoryStore(db) as reopened:
        rows = reopened.recall_history(limit=50)
        assert len(rows) == 20
        assert rows[0]["message"] == "msg-19"
        assert rows[-1]["message"] == "msg-0"
        assert rows[0]["meta"] == {"seq": 19}
        assert rows[0]["frame_path"] == "frames/19.png"


def test_recall_history_filters_and_sql_injection_safety(tmp_path: Path):
    db = tmp_path / "history.db"
    with HistoryStore(db) as store:
        store.record_event(
            "popup",
            "100% boost ready_now",
            farm="f1",
            account="alpha",
            screen="village",
            meta={"tag": "promo_banner"},
            ts=100.0,
        )
        store.record_event(
            "ocr_failure",
            "loot read failed",
            farm="f2",
            account="beta",
            screen="scout_screen",
            meta={"hint": "blurry"},
            ts=200.0,
        )
        store.record_event(
            "attack",
            "deployed dragons",
            farm="f1",
            account="alpha",
            screen="battle",
            meta={"arm": "zap_drag"},
            ts=300.0,
        )

        assert len(store.recall_history(farm="f1")) == 2
        assert len(store.recall_history(kind="ocr_failure")) == 1
        assert len(store.recall_history(since=150.0, until=250.0)) == 1
        assert store.recall_history(query="scout")[0]["kind"] == "ocr_failure"
        assert store.recall_history(query="zap_drag")[0]["kind"] == "attack"
        assert store.recall_history(query="beta")[0]["farm"] == "f2"
        assert store.recall_history(query="promo_banner")[0]["kind"] == "popup"

        # LIKE wildcards must be escaped as literal characters.
        assert len(store.recall_history(query="100%")) == 1
        assert store.recall_history(query="100X") == []
        assert len(store.recall_history(query="ready_now")) == 1
        assert store.recall_history(query="readyXnow") == []

        # SQL injection attempts must be treated as plain text and leave tables intact.
        for payload in (
            "' OR 1=1 --",
            "'; DROP TABLE events; --",
            "\" UNION SELECT 1,2,3,4,5,6,7,8,9 --",
        ):
            assert store.recall_history(query=payload) == []
            assert store.recall_history(farm=payload) == []
            assert store.recall_history(kind=payload) == []

        assert len(store.recall_history(limit=10)) == 3
        assert store.recall_history(limit=0) == []


def test_malformed_metadata_never_crashes(tmp_path: Path):
    db = tmp_path / "meta.db"
    circular: dict[str, object] = {}
    circular["self"] = circular

    with HistoryStore(db) as store:
        store.record_event(
            "diag",
            "non-json values",
            meta={
                "path": Path("a/b/c.png"),
                "when": datetime(2026, 12, 29, 10, 0, tzinfo=UTC),
                "tags": {"x", "y"},
                "obj": object(),
            },
            ts=10.0,
        )
        store.record_event("diag", "circular", meta=circular, ts=20.0)
        store.record_event("diag", "bad str", meta={"bad": _BadStr()}, ts=30.0)
        store.record_event("diag", "scalar", meta="plain-string", ts=40.0)
        store.record_event("diag", "none", meta=None, ts=50.0)

        rows = store.recall_history(limit=10)
        assert len(rows) == 5
        by_msg = {row["message"]: row["meta"] for row in rows}
        assert by_msg["non-json values"]["path"].endswith("c.png")
        assert "_unserializable" in by_msg["circular"]
        assert "_unserializable" in by_msg["bad str"]
        assert by_msg["scalar"] == {"_value": "plain-string"}
        assert by_msg["none"] == {}


def test_battles_recall_and_summary_aggregation(tmp_path: Path):
    db = tmp_path / "battles.db"
    with HistoryStore(db) as store:
        store.record_event("popup", "p1", farm="f1", ts=100.0)
        store.record_event("popup", "p2", farm="f1", ts=200.0)
        store.record_event("attack", "a1", farm="f1", ts=250.0)
        store.record_event("attack", "a2", farm="f2", ts=260.0)

        store.record_battle(
            farm="f1",
            account="main",
            gold=500_000,
            elixir=400_000,
            dark=3_000,
            stars=3,
            damage=100.0,
            duration_s=90.0,
            strategy_arm="dragons",
            result="win",
            notes="clean",
            ts=120.0,
        )
        store.record_battle(
            farm="f1",
            account="main",
            gold=200_000,
            elixir=100_000,
            dark=1_000,
            stars=0,
            damage=40.0,
            duration_s=60.0,
            strategy_arm="dragons",
            result="loss",
            ts=220.0,
        )
        store.record_battle(
            farm="f1",
            account="main",
            gold=300_000,
            elixir=250_000,
            dark=2_000,
            stars=None,
            damage=None,
            duration_s=None,
            result="win",
            ts=240.0,
        )
        store.record_battle(
            farm="f2",
            account="alt",
            gold=999_999,
            elixir=888_888,
            dark=9_999,
            stars=2,
            damage=80.0,
            duration_s=75.0,
            ts=255.0,
        )

        f1_battles = store.recall_battles(farm="f1", since=200.0)
        assert len(f1_battles) == 2
        assert f1_battles[0]["result"] == "win"
        assert store.recall_battles(limit=0) == []

        s_f1 = store.summary(farm="f1")
        assert s_f1["events"] == 3
        assert s_f1["events_by_kind"] == {"attack": 1, "popup": 2}
        assert s_f1["battles"] == 3
        assert s_f1["wins"] == 2
        assert s_f1["losses"] == 1
        assert (s_f1["gold"], s_f1["elixir"], s_f1["dark"]) == (1_000_000, 750_000, 6_000)
        assert s_f1["avg_stars"] == 1.5
        assert s_f1["avg_damage"] == 70.0
        assert s_f1["avg_duration_s"] == 75.0

        s_since = store.summary(farm="f1", since=210.0)
        assert s_since["events"] == 1
        assert s_since["battles"] == 2
        assert s_since["gold"] == 500_000

        s_empty = store.summary(farm="no_such_farm")
        assert s_empty["events"] == 0
        assert s_empty["battles"] == 0
        assert s_empty["avg_stars"] is None
        assert s_empty["avg_gold"] == 0.0


def test_prune_removes_old_rows(tmp_path: Path):
    db = tmp_path / "prune.db"
    now = time.time()
    old_ts = now - 40 * 86400.0
    recent_ts = now - 5 * 86400.0

    with HistoryStore(db) as store:
        store.record_event("old", "drop me", ts=old_ts)
        store.record_event("new", "keep me", ts=recent_ts)
        store.record_battle(farm="f1", gold=100, ts=old_ts)
        store.record_battle(farm="f1", gold=200, ts=recent_ts)

        deleted = store.prune(keep_days=30)
        assert deleted == 2
        assert [r["kind"] for r in store.recall_history()] == ["new"]
        assert [r["gold"] for r in store.recall_battles()] == [200]

        with pytest.raises(ValueError, match="non-negative"):
            store.prune(keep_days=-1)


def test_concurrent_writes_are_thread_safe(tmp_path: Path):
    db = tmp_path / "concurrent.db"
    errors: list[BaseException] = []
    threads_n = 8
    per_thread = 25

    with HistoryStore(db, rolling_len=16) as store:
        def worker(tid: int) -> None:
            try:
                for i in range(per_thread):
                    store.record_event(
                        "tick",
                        f"t{tid}-{i}",
                        farm=f"f{tid % 2}",
                        meta={"tid": tid, "i": i},
                    )
                    store.record_battle(farm=f"f{tid % 2}", gold=10, elixir=20, dark=1, stars=1)
                    if i % 5 == 0:
                        _ = store.rolling.snapshot(limit=4)
                        _ = store.rolling.format_compact(limit=4)
                        _ = store.recall_history(limit=5)
            except BaseException as exc:  # pragma: no cover - surfaced by assert below
                errors.append(exc)

        threads = [threading.Thread(target=worker, args=(t,)) for t in range(threads_n)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()

        assert errors == []
        summary = store.summary()
        assert summary["events"] == threads_n * per_thread
        assert summary["battles"] == threads_n * per_thread
        assert summary["gold"] == threads_n * per_thread * 10
        assert len(store.rolling) == 16


def test_closed_store_raises_and_close_is_idempotent(tmp_path: Path):
    store = HistoryStore(tmp_path / "closed.db")
    store.close()
    store.close()
    with pytest.raises(RuntimeError, match="closed"):
        store.record_event("x", "y")
    with pytest.raises(RuntimeError, match="closed"):
        store.recall_history()


def test_memory_db_and_negative_maxlen():
    with pytest.raises(ValueError, match="non-negative"):
        RollingContext(maxlen=-1)

    with HistoryStore(":memory:", rolling_len=4) as store:
        eid = store.record_event("boot", "in-memory")
        assert eid == 1
        assert len(store.rolling) == 1
        assert store.recall_history()[0]["message"] == "in-memory"
