"""Opt-in, local tactical evolution. SQLite schema version 1.

COC_EVOLUTION=1 enables battle telemetry and evaluation. COC_EVOLUTION_SHARE=1
also enables aggregate proposal hints in the installation's evolution_shared.sqlite3
(override its location with COC_EVOLUTION_SHARED_DB). Shared rows contain only
coarse objective/base/army buckets, a parameter, a direction and a count of
promotions. They cannot supply rewards, switch a policy or bypass local evaluation.

Read battles with battle_results and decisions with decision_timeline, joined by
battle_id. params_json holds the exact applied settings, including static fallbacks.
contexts points to the incumbent. policy_versions records immutable settings and
their lineage. experiments and matched_results expose comparisons and evidence;
policy_changes records every promotion and rollback. Times are Unix seconds,
except elapsed_ms in the timeline. Pending rows can survive process termination;
stale assignments are closed as interrupted and never receive a reward.
Timeline writes are batched at the entry-plan, battle-end and final-result
boundaries. A hard stop can lose events buffered since the last boundary.
"""

from __future__ import annotations

import json
import logging
import math
import os
import secrets
import sqlite3
import time
from contextlib import contextmanager
from dataclasses import dataclass, field
from pathlib import Path
from uuid import uuid4

log = logging.getLogger(__name__)

# Bump the matching revision when the tactical or scoring semantics change.
MATCH_REVISION = 2
SCHEMA_VERSION = 1
LOCAL_APPLICATION_ID = 0x434F4345
SHARED_APPLICATION_ID = 0x434F4353
PAIR_TTL = 2 * 60 * 60
MIN_PAIRS = 16
TRIAL_LIMIT = 128
MONITOR_LIMIT = 64
MONITOR_GUARD = 16
RETEST_AFTER = 30 * 24 * 60 * 60
MARGIN = 0.015
MAX_EVENTS = 512
STAKES = (0.20, 0.45, 0.70, 0.95)

BOUNDS = {
    "th_weight_mult": (0.75, 1.65, 0.12),
    "sweeper_mult": (0.75, 1.85, 0.15),
    "rage_lead": (0.30, 0.65, 0.04),
    "rage_gap_mult": (0.75, 1.20, 0.06),
    "freeze_bias": (0.80, 1.45, 0.10),
    "funnel_extra": (0, 2, 1),
}

SCHEMA = """
CREATE TABLE IF NOT EXISTS contexts (
    id INTEGER PRIMARY KEY, account_scope TEXT NOT NULL, match_key TEXT NOT NULL,
    archetype TEXT NOT NULL, objective TEXT NOT NULL,
    incumbent_id INTEGER REFERENCES policy_versions(id), turn INTEGER NOT NULL DEFAULT 0,
    guard_pairs INTEGER NOT NULL DEFAULT 0, UNIQUE(account_scope, match_key)
);
CREATE TABLE IF NOT EXISTS policy_versions (
    id INTEGER PRIMARY KEY, context_id INTEGER NOT NULL REFERENCES contexts(id),
    parent_id INTEGER REFERENCES policy_versions(id), seed_arm TEXT NOT NULL,
    params_json TEXT NOT NULL, parameter TEXT, direction INTEGER,
    created_at REAL NOT NULL
);
CREATE TABLE IF NOT EXISTS experiments (
    id INTEGER PRIMARY KEY, context_id INTEGER NOT NULL REFERENCES contexts(id),
    serial INTEGER NOT NULL, kind TEXT NOT NULL CHECK(kind IN ('trial', 'monitor')),
    baseline_id INTEGER NOT NULL REFERENCES policy_versions(id),
    candidate_id INTEGER NOT NULL REFERENCES policy_versions(id),
    status TEXT NOT NULL DEFAULT 'open',
    pairs INTEGER NOT NULL DEFAULT 0, complete_pairs INTEGER NOT NULL DEFAULT 0,
    mean_difference REAL, benefit_e REAL, harm_e REAL,
    created_at REAL NOT NULL, ended_at REAL,
    UNIQUE(context_id, serial)
);
CREATE UNIQUE INDEX IF NOT EXISTS one_open_experiment
    ON experiments(context_id, kind) WHERE status = 'open';
CREATE TABLE IF NOT EXISTS pairs (
    id INTEGER PRIMARY KEY, experiment_id INTEGER NOT NULL REFERENCES experiments(id),
    first_variant TEXT NOT NULL CHECK(first_variant IN ('baseline', 'candidate')),
    created_at REAL NOT NULL, closed_at REAL
);
CREATE UNIQUE INDEX IF NOT EXISTS one_open_pair_per_experiment
    ON pairs(experiment_id) WHERE closed_at IS NULL;
CREATE TABLE IF NOT EXISTS battles (
    battle_id TEXT PRIMARY KEY, context_id INTEGER NOT NULL REFERENCES contexts(id),
    version_id INTEGER NOT NULL REFERENCES policy_versions(id), pair_id INTEGER REFERENCES pairs(id),
    variant TEXT NOT NULL CHECK(variant IN ('incumbent', 'baseline', 'candidate')),
    params_json TEXT NOT NULL, started_at REAL NOT NULL, finished_at REAL,
    quality TEXT NOT NULL DEFAULT 'pending' CHECK(quality IN
        ('pending', 'complete', 'missing_result', 'partial_result', 'unstable_result',
         'invalid_result', 'missing_loot', 'interrupted')),
    stars INTEGER, damage INTEGER, taken REAL, reward REAL,
    failures_json TEXT NOT NULL DEFAULT '[]', dropped_events INTEGER NOT NULL DEFAULT 0,
    UNIQUE(pair_id, variant),
    CHECK ((quality = 'complete' AND reward IS NOT NULL AND reward BETWEEN 0 AND 1
            AND stars IS NOT NULL AND stars BETWEEN 0 AND 3
            AND damage IS NOT NULL AND damage BETWEEN 0 AND 100)
        OR (quality <> 'complete' AND reward IS NULL))
);
CREATE INDEX IF NOT EXISTS unfinished_battles ON battles(context_id, started_at)
    WHERE quality = 'pending';
CREATE TABLE IF NOT EXISTS decisions (
    battle_id TEXT NOT NULL REFERENCES battles(battle_id), sequence INTEGER NOT NULL,
    elapsed_ms INTEGER NOT NULL, category TEXT NOT NULL, action TEXT NOT NULL,
    details_json TEXT NOT NULL, PRIMARY KEY(battle_id, sequence)
);
CREATE TABLE IF NOT EXISTS policy_changes (
    id INTEGER PRIMARY KEY, context_id INTEGER NOT NULL REFERENCES contexts(id),
    experiment_id INTEGER NOT NULL REFERENCES experiments(id),
    old_version_id INTEGER NOT NULL REFERENCES policy_versions(id),
    new_version_id INTEGER NOT NULL REFERENCES policy_versions(id),
    action TEXT NOT NULL CHECK(action IN ('promote', 'rollback')), changed_at REAL NOT NULL
);
CREATE VIEW IF NOT EXISTS battle_results AS
    SELECT b.*, c.archetype, c.objective, p.seed_arm
    FROM battles b JOIN contexts c ON c.id = b.context_id JOIN policy_versions p ON p.id = b.version_id;
CREATE VIEW IF NOT EXISTS decision_timeline AS SELECT * FROM decisions;
CREATE VIEW IF NOT EXISTS matched_results AS
    SELECT p.id AS pair_id, p.experiment_id, p.first_variant, p.created_at, p.closed_at,
           b.battle_id AS baseline_battle_id, b.quality AS baseline_quality, b.reward AS baseline_reward,
           c.battle_id AS candidate_battle_id, c.quality AS candidate_quality, c.reward AS candidate_reward,
           c.reward - b.reward AS difference
    FROM pairs p LEFT JOIN battles b ON b.pair_id = p.id AND b.variant = 'baseline'
                 LEFT JOIN battles c ON c.pair_id = p.id AND c.variant = 'candidate';
"""

SHARED_SCHEMA = """
CREATE TABLE IF NOT EXISTS context_hints (
    context TEXT NOT NULL, parameter TEXT NOT NULL, direction INTEGER NOT NULL,
    promotions INTEGER NOT NULL, PRIMARY KEY(context, parameter, direction)
);
"""


def _json(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), allow_nan=False)


def _open(path: Path) -> sqlite3.Connection:
    path.parent.mkdir(parents=True, exist_ok=True)
    db = sqlite3.connect(path, timeout=1, isolation_level=None)
    try:
        db.row_factory = sqlite3.Row
        db.execute("PRAGMA foreign_keys = ON")
        deadline = time.monotonic() + 1
        while True:
            try:
                if db.execute("PRAGMA journal_mode").fetchone()[0] == "wal":
                    return db
                if db.execute("PRAGMA journal_mode = WAL").fetchone()[0] == "wal":
                    return db
                raise sqlite3.OperationalError("WAL unavailable")
            except sqlite3.OperationalError as exc:
                # SQLite can return BUSY immediately while two new connections
                # both try to change journal mode, even with a busy timeout.
                code = getattr(exc, "sqlite_errorcode", 0)
                if code & 255 == sqlite3.SQLITE_BUSY and time.monotonic() < deadline:
                    time.sleep(0.02)
                    continue
                raise
    except BaseException:
        db.close()
        raise


@contextmanager
def _transaction(path: Path, *, shared: bool = False):
    db = _open(path)
    try:
        db.execute("BEGIN IMMEDIATE")
        with db:
            version = db.execute("PRAGMA user_version").fetchone()[0]
            application_id = db.execute("PRAGMA application_id").fetchone()[0]
            expected_id = SHARED_APPLICATION_ID if shared else LOCAL_APPLICATION_ID
            if version == 0 and application_id == 0 and not db.execute("SELECT 1 FROM sqlite_schema LIMIT 1").fetchone():
                schema = SHARED_SCHEMA if shared else SCHEMA
                for statement in schema.strip().rstrip(";").split(";"):
                    db.execute(statement)
                db.execute(f"PRAGMA application_id = {expected_id}")
                db.execute(f"PRAGMA user_version = {SCHEMA_VERSION}")
            elif version != SCHEMA_VERSION or application_id != expected_id:
                raise sqlite3.DatabaseError(f"unrecognized evolution database or schema {version}")
            yield db
    finally:
        db.close()


def shared_context(objective: str, archetype: str) -> str | None:
    """Only allow named buckets into the shared store, even if inputs change."""
    parts = archetype.split("|")
    allowed = (
        {"th14+", "th11_13", "th_low"},
        {"wide", "compact", "std"},
        {"core", "spread", "mixed"},
        {"air", "ground", "mixed"},
    )
    if (objective in {"farming", "balanced", "max_stars"} and len(parts) == len(allowed)
            and all(part in values for part, values in zip(parts, allowed))):
        return "|".join((objective, *parts))
    return None


def _proposal(db, context_id, incumbent, tunable, hints, now):
    params = json.loads(incumbent["params_json"])
    tested = {
        row["params_json"]: row["last_tested"]
        for row in db.execute(
            """SELECT params_json, MAX(created_at) AS last_tested FROM policy_versions
               WHERE context_id = ? GROUP BY params_json""",
            (context_id,),
        )
    }
    options = []
    for parameter, (low, high, step) in BOUNDS.items():
        if parameter not in tunable:
            continue
        for direction in (1, -1):
            value = round(min(high, max(low, params[parameter] + step * direction)), 4)
            if value == params[parameter]:
                continue
            changed = {**params, parameter: int(value) if parameter == "funnel_extra" else value}
            encoded = _json(changed)
            if tested.get(encoded, -math.inf) < now - RETEST_AFTER:
                options.append((parameter, direction, encoded))
    # A peer aggregate only orders proposals with the same local test history.
    return min(options, key=lambda item: (tested.get(item[2], -math.inf), -hints.get(item[:2], 0)), default=None)


def _evidence(differences, direction: int) -> float:
    """Mixture of bounded-mean e-processes, valid at repeated looks.

    Under the null each randomized matched pair has conditional expected
    improvement <= MARGIN. An unknown pair contributes the smallest possible
    factor, so selective result loss cannot increase either side's evidence.
    """
    products = [1.0] * len(STAKES)
    for difference in differences:
        value = -1.0 if difference is None else direction * difference
        scaled = (value - MARGIN) / (1 + MARGIN)
        for index, stake in enumerate(STAKES):
            products[index] *= 1 + stake * scaled
    return sum(products) / len(products)


@dataclass
class Episode:
    store: Store
    battle_id: str
    seed_arm: str
    params: dict[str, int | float]
    share_key: str | None
    started: float = field(default_factory=time.monotonic)
    events: list = field(default_factory=list)
    dropped: int = 0
    written: int = 0
    closed: bool = False

    def event(self, category, action, **details):
        if self.closed:
            return
        if len(self.events) >= MAX_EVENTS:
            self.dropped += 1
        else:
            elapsed = round((time.monotonic() - self.started) * 1000)
            self.events.append((elapsed, category, action, details))

    def finish(self, **result):
        if not self.closed:
            self.store.finish(self, **result)
            self.closed = True

    def checkpoint(self):
        if not self.closed and self.written < len(self.events):
            with _transaction(self.store.path) as db:
                pending = db.execute(
                    "SELECT 1 FROM battles WHERE battle_id = ? AND quality = 'pending'", (self.battle_id,)
                ).fetchone()
                if pending:
                    self.write_events(db)
            self.written = len(self.events)

    def write_events(self, db):
        db.executemany(
            "INSERT INTO decisions VALUES (?, ?, ?, ?, ?, ?)",
            ((self.battle_id, number, elapsed, category, action, _json(details))
             for number, (elapsed, category, action, details)
             in enumerate(self.events[self.written:], self.written + 1)),
        )


class Store:
    def __init__(self, path: Path, shared_path: Path | None = None):
        self.path = path
        self.shared_path = shared_path

    def _hints(self, key):
        if self.shared_path is not None and key is not None:
            try:
                with _transaction(self.shared_path, shared=True) as db:
                    return {
                        (r["parameter"], r["direction"]): r["promotions"]
                        for r in db.execute("SELECT * FROM context_hints WHERE context = ?", (key,))
                    }
            except (sqlite3.Error, OSError) as exc:
                log.warning("Evolution shared hints unavailable: %s", exc)
        return {}

    def _publish(self, key, parameter, direction):
        if self.shared_path is not None and key is not None:
            try:
                with _transaction(self.shared_path, shared=True) as db:
                    db.execute(
                        """INSERT INTO context_hints VALUES (?, ?, ?, 1)
                           ON CONFLICT(context, parameter, direction)
                           DO UPDATE SET promotions = promotions + 1""",
                        (key, parameter, direction),
                    )
            except (sqlite3.Error, OSError) as exc:
                log.warning("Evolution promotion saved locally; shared hint unavailable: %s", exc)

    def begin(self, *, account, match_key, archetype, objective, seed_arm, seed_params, tunable):
        now = time.time()
        battle_id = uuid4().hex
        key = shared_context(objective, archetype)
        hints = self._hints(key) if tunable else {}
        with _transaction(self.path) as db:
            db.execute(
                """INSERT INTO contexts(account_scope, match_key, archetype, objective) VALUES (?, ?, ?, ?)
                   ON CONFLICT(account_scope, match_key) DO NOTHING""",
                (account, match_key, archetype, objective),
            )
            context = db.execute(
                "SELECT * FROM contexts WHERE account_scope = ? AND match_key = ?", (account, match_key)
            ).fetchone()
            context_id = context["id"]
            incumbent_id = context["incumbent_id"]
            if incumbent_id is None:
                incumbent_id = db.execute(
                    """INSERT INTO policy_versions(context_id, seed_arm, params_json, created_at)
                       VALUES (?, ?, ?, ?)""",
                    (context_id, seed_arm, _json(seed_params), now),
                ).lastrowid
                db.execute("UPDATE contexts SET incumbent_id = ? WHERE id = ?", (incumbent_id, context_id))
            self._expire(db, account, now)
            context = db.execute("SELECT * FROM contexts WHERE id = ?", (context_id,)).fetchone()
            incumbent = db.execute("SELECT * FROM policy_versions WHERE id = ?", (context["incumbent_id"],)).fetchone()
            pair_id, variant, version = self._assign(db, context, incumbent, tunable, hints, now)
            db.execute(
                """INSERT INTO battles(battle_id, context_id, version_id, pair_id, variant, params_json, started_at)
                   VALUES (?, ?, ?, ?, ?, ?, ?)""",
                (battle_id, context_id, version["id"], pair_id, variant, version["params_json"], now),
            )
            db.execute(
                "INSERT INTO decisions VALUES (?, 0, 0, 'tactics', 'assigned', ?)",
                (battle_id, _json({"version_id": version["id"], "variant": variant, "pair_id": pair_id})),
            )
        return Episode(self, battle_id, version["seed_arm"], json.loads(version["params_json"]), key)

    def _expire(self, db, account, now):
        expired = db.execute(
            """SELECT p.id FROM pairs p JOIN experiments e ON e.id = p.experiment_id
               JOIN contexts c ON c.id = e.context_id
               WHERE c.account_scope = ? AND p.closed_at IS NULL AND p.created_at < ?""",
            (account, now - PAIR_TTL),
        ).fetchall()
        db.execute(
            """UPDATE battles SET finished_at = ?, quality = 'interrupted', failures_json = '["assignment_expired"]'
               WHERE quality = 'pending' AND started_at < ?
               AND context_id IN (SELECT id FROM contexts WHERE account_scope = ?)""",
            (now, now - PAIR_TTL, account),
        )
        for pair in expired:
            db.execute(
                """UPDATE battles SET finished_at = ?, quality = 'interrupted', failures_json = '["assignment_expired"]'
                   WHERE pair_id = ? AND quality = 'pending'""",
                (now, pair["id"]),
            )
            # Expiry creates missing evidence, so it cannot trigger a policy change.
            self._close_pair(db, pair["id"], now, expired=True)

    def _assign(self, db, context, incumbent, tunable, hints, now):
        if not tunable:
            return None, "incumbent", incumbent
        context_id = context["id"]
        experiments = {
            row["kind"]: row for row in db.execute(
                "SELECT * FROM experiments WHERE context_id = ? AND status = 'open'", (context_id,)
            )
        }
        pending = db.execute(
            """SELECT p.*, e.baseline_id, e.candidate_id FROM pairs p
               JOIN experiments e ON e.id = p.experiment_id
               WHERE e.context_id = ? AND e.status = 'open' AND p.closed_at IS NULL
               ORDER BY p.id""",
            (context_id,),
        ).fetchall()
        for pair in pending:
            rows = db.execute("SELECT quality FROM battles WHERE pair_id = ?", (pair["id"],)).fetchall()
            if len(rows) == 1 and rows[0]["quality"] != "pending":
                variant = "candidate" if pair["first_variant"] == "baseline" else "baseline"
                version = db.execute("SELECT * FROM policy_versions WHERE id = ?", (pair[f"{variant}_id"],)).fetchone()
                return pair["id"], variant, version
        if pending:
            return None, "incumbent", incumbent

        parent = incumbent["parent_id"]
        monitor = parent is not None and (context["guard_pairs"] < MONITOR_GUARD or context["turn"] % 2 == 1)
        kind = "monitor" if monitor else "trial"
        experiment = experiments.get(kind)
        if experiment is None and kind == "trial":
            proposal = _proposal(db, context_id, incumbent, tunable, hints, now)
            if proposal is not None:
                parameter, direction, params = proposal
                candidate_id = db.execute(
                    """INSERT INTO policy_versions
                       (context_id, parent_id, seed_arm, params_json, parameter, direction, created_at)
                       VALUES (?, ?, ?, ?, ?, ?, ?)""",
                    (context_id, incumbent["id"], incumbent["seed_arm"], params, parameter, direction, now),
                ).lastrowid
                experiment = self._experiment(db, context_id, kind, incumbent["id"], candidate_id, now)
            elif parent is not None:
                kind, experiment = "monitor", experiments.get("monitor")
        if experiment is None and kind == "monitor":
            experiment = self._experiment(db, context_id, kind, parent, incumbent["id"], now)
        if experiment is None:
            return None, "incumbent", incumbent
        variant = secrets.choice(("baseline", "candidate"))
        pair_id = db.execute(
            "INSERT INTO pairs(experiment_id, first_variant, created_at) VALUES (?, ?, ?)",
            (experiment["id"], variant, now),
        ).lastrowid
        db.execute("UPDATE contexts SET turn = turn + 1 WHERE id = ?", (context_id,))
        version = db.execute("SELECT * FROM policy_versions WHERE id = ?", (experiment[f"{variant}_id"],)).fetchone()
        return pair_id, variant, version

    @staticmethod
    def _experiment(db, context_id, kind, baseline, candidate, now):
        serial = db.execute(
            "SELECT COALESCE(MAX(serial), 0) + 1 FROM experiments WHERE context_id = ?", (context_id,)
        ).fetchone()[0]
        experiment_id = db.execute(
            """INSERT INTO experiments(context_id, serial, kind, baseline_id, candidate_id, created_at)
               VALUES (?, ?, ?, ?, ?, ?)""",
            (context_id, serial, kind, baseline, candidate, now),
        ).lastrowid
        return db.execute("SELECT * FROM experiments WHERE id = ?", (experiment_id,)).fetchone()

    def finish(self, episode, *, quality, stars=None, damage=None, taken=None, reward=None, failures=()):
        now = time.time()
        promotion = None
        with _transaction(self.path) as db:
            updated = db.execute(
                """UPDATE battles SET finished_at = ?, quality = ?, stars = ?, damage = ?, taken = ?,
                   reward = ?, failures_json = ?, dropped_events = ?
                   WHERE battle_id = ? AND quality = 'pending' RETURNING pair_id""",
                (now, quality, stars, damage, taken, reward, _json(failures), episode.dropped, episode.battle_id),
            ).fetchone()
            if updated is None:
                return
            episode.write_events(db)
            elapsed = round((time.monotonic() - episode.started) * 1000)
            db.execute(
                "INSERT INTO decisions VALUES (?, ?, ?, 'result', ?, ?)",
                (episode.battle_id, len(episode.events) + 1, elapsed, quality, _json({"reward": reward})),
            )
            pair_id = updated["pair_id"]
            if pair_id is not None:
                finished = db.execute(
                    "SELECT COUNT(*) FROM battles WHERE pair_id = ? AND quality <> 'pending'", (pair_id,)
                ).fetchone()[0]
                if finished == 2:
                    promotion = self._close_pair(db, pair_id, now)
        if promotion is not None:
            self._publish(episode.share_key, *promotion)

    def _close_pair(self, db, pair_id, now, *, expired=False):
        row = db.execute(
            "UPDATE pairs SET closed_at = ? WHERE id = ? AND closed_at IS NULL RETURNING experiment_id",
            (now, pair_id),
        ).fetchone()
        if row is None:
            return None
        experiment = db.execute("SELECT * FROM experiments WHERE id = ?", (row["experiment_id"],)).fetchone()
        if experiment["status"] != "open":
            return None
        eid, cid = experiment["id"], experiment["context_id"]
        monitor = experiment["kind"] == "monitor"
        differences = [r[0] for r in db.execute(
            "SELECT difference FROM matched_results WHERE experiment_id = ? AND closed_at IS NOT NULL ORDER BY pair_id",
            (eid,),
        )]
        complete = [value for value in differences if value is not None]
        benefit, harm = _evidence(differences, 1), _evidence(differences, -1)
        db.execute(
            """UPDATE experiments SET pairs = ?, complete_pairs = ?, mean_difference = ?,
               benefit_e = ?, harm_e = ? WHERE id = ?""",
            (len(differences), len(complete), sum(complete) / len(complete) if complete else None,
             benefit, harm, eid),
        )
        if monitor and complete and differences[-1] is not None:
            db.execute("UPDATE contexts SET guard_pairs = guard_pairs + 1 WHERE id = ?", (cid,))
        # Spend at most 5% per matching context over every experiment and direction.
        threshold = 2 * math.pi ** 2 * experiment["serial"] ** 2 / (6 * 0.05)
        status, action = None, None
        if not expired and len(complete) >= MIN_PAIRS:
            if harm >= threshold:
                status, action = ("rolled_back", "rollback") if monitor else ("rejected", None)
            elif not monitor and benefit >= threshold:
                status, action = "promoted", "promote"
        if status is None and len(differences) >= (MONITOR_LIMIT if monitor else TRIAL_LIMIT):
            status = "renewed" if monitor else "inconclusive"
        if status is not None:
            db.execute("UPDATE experiments SET status = ?, ended_at = ? WHERE id = ?", (status, now, eid))
        if action is None:
            return None
        old, new = experiment["baseline_id"], experiment["candidate_id"]
        if action == "rollback":
            old, new = new, old
        db.execute("UPDATE contexts SET incumbent_id = ?, guard_pairs = 0, turn = 0 WHERE id = ?", (new, cid))
        db.execute(
            """INSERT INTO policy_changes(context_id, experiment_id, old_version_id, new_version_id, action, changed_at)
               VALUES (?, ?, ?, ?, ?, ?)""",
            (cid, eid, old, new, action, now),
        )
        db.execute(
            "UPDATE experiments SET status = 'superseded', ended_at = ? WHERE context_id = ? AND status = 'open'",
            (now, cid),
        )
        if action == "promote":
            version = db.execute("SELECT parameter, direction FROM policy_versions WHERE id = ?", (new,)).fetchone()
            return version["parameter"], version["direction"]
        return None
