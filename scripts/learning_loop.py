"""Local evidence review. Candidate edits stay in separate Orca worktrees."""
from __future__ import annotations

import argparse
from collections import Counter
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import time
from uuid import uuid4

ROOT = Path(__file__).resolve().parents[1]
TAG = re.compile(r"[a-z][a-z0-9_]{1,48}$")


def atomic(path, data):
    tmp = path.with_name(path.name + uuid4().hex + ".tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf8")
    tmp.replace(path)


def summarize(history):
    issues = Counter()
    valid = []
    for row in history:
        if row.get("stars") not in (0, 1, 2, 3) or row.get("damage") is None:
            continue
        valid.append(row)
        issues.update(set(tag for tag in row.get("failures", [])
                          if isinstance(tag, str) and TAG.fullmatch(tag)))
    triples = sum(row["stars"] == 3 for row in valid)
    return len(valid), triples, issues


def review(root, issue, count, total):
    """Ask Orca Flow to propose a patch only. No publishing or activation."""
    tag = "review-" + uuid4().hex[:10]
    def run(*args):
        return subprocess.check_output(args, cwd=root, text=True, timeout=120).strip()

    sha = run("git", "rev-parse", "HEAD")
    branch = run("git", "branch", "--show-current")
    if not branch:
        raise RuntimeError("Expected a branch")
    run("orca.exe", "worktree", "create", "--name", tag, "--branch", tag,
        "--repo", "path:" + str(root), "--base-branch", branch, "--setup", "skip")
    worktrees = run("git", "worktree", "list", "--porcelain").split("\n\n")
    entry, = [v for v in worktrees if "branch refs/heads/" + tag in v.splitlines()]
    checkout = Path(entry.splitlines()[0].removeprefix("worktree "))
    if checkout == root or "HEAD " + sha not in entry.splitlines():
        raise RuntimeError("Unexpected review checkout")
    prompt = (f"Investigate diagnostic {issue} recorded in {count} of {total} recent battles. "
              "Use offline evidence. Propose a minimal tactical fix and replay fixture in separate "
              "files only if justified. Preserve scoring, evaluation gates and existing tests. "
              "No publishing, commits, credentials, or emulator actions.")
    launcher = Path.home() / ".local/bin/orca_flow.py"
    import sys
    result = subprocess.run([sys.executable, str(launcher), prompt], cwd=checkout,
                            timeout=3600, check=False)
    return f"{tag} from {sha[:10]} / " + ("checks passed, pending review" if result.returncode == 0
                                         else "generation or checks failed")


def cycle(path, agents=False, batch=500):
    excluded = 0
    if path.with_name("evolution.sqlite3").exists():
        rows, excluded = export_database(path)
    else:
        rows = json.loads(path.read_text(encoding="utf-8-sig"))["history"]
    n, triples, issues = summarize(rows[-batch:])
    report = path.with_name("intelligence.json")
    state = path.with_name("review-state.json")
    old = json.loads(state.read_text()) if state.exists() else {}
    status = old.get("status", "Review disabled" if not agents else "Collecting evidence")
    now = time.time()
    if agents and n >= batch and issues and issues.most_common(1)[0][1] >= 20:
        issue, count = issues.most_common(1)[0]
        if now - old.get("at", 0) >= 86400 and rows[-1].get("time") != old.get("last"):
            try:
                with state.with_suffix(".lock").open("x") as lock:
                    lock.write(str(os.getpid()))
            except FileExistsError:
                status = "Review already running"
            else:
                try:
                    current = json.loads(state.read_text()) if state.exists() else {}
                    if current == old:
                        try:
                            status = review(ROOT, issue, count, n)
                        except (OSError, RuntimeError, subprocess.SubprocessError, ValueError) as exc:
                            status = "Review failed: " + type(exc).__name__
                        atomic(state, dict(at=now, last=rows[-1].get("time"), status=status))
                finally:
                    state.with_suffix(".lock").unlink(missing_ok=True)
    events, versions = replay(path.parent)
    atomic(report, dict(status=f"{n} readable battles / {triples} triples / {excluded} excluded in history",
                        events=events, versions=versions,
                        vision=os.getenv("COC_VISION_STATUS") or os.getenv("COCFARM_R8_DIR") or "Bundled model configuration",
                        agents=status, issues=issues))
    return report



def export_database(path):
    from contextlib import closing
    from datetime import datetime, timezone
    file = path.with_name("evolution.sqlite3")
    with closing(sqlite3.connect(file.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        db.row_factory = sqlite3.Row
        records = db.execute("SELECT * FROM battle_results WHERE finished_at IS NOT NULL "
                             "ORDER BY finished_at DESC LIMIT 1000").fetchall()
    history, groups = [], {}
    excluded = 0
    for row in reversed(records):
        if row["quality"] != "complete":
            excluded += 1
            continue
        arm = f"{row['seed_arm']} v{row['version_id']}"
        arch = row["archetype"]
        failures = json.loads(row["failures_json"])
        stats = groups.setdefault(arch, {}).setdefault(arm, {
            "n": 0, "mean_reward": 0., "stars_sum": 0, "failures": Counter()})
        stats["n"] += 1
        stats["stars_sum"] += row["stars"]
        stats["failures"].update(failures)
        stats["mean_reward"] += (row["reward"] - stats["mean_reward"]) / stats["n"]
        history.append(dict(time=datetime.fromtimestamp(row["finished_at"], timezone.utc).isoformat(),
                            battle_id=row["battle_id"], archetype=arch, arm=arm, stars=row["stars"],
                            reward=row["reward"], damage=row["damage"], taken=row["taken"],
                            failures=failures))
    atomic(path.with_name("evolution_dashboard.json"),
           dict(history=history, archetypes=groups, version=1,
                anomalies=sum(len(r["failures"]) for r in history)))
    return history, excluded


def replay(folder, battle=None):
    file = folder / "evolution.sqlite3"
    if not file.exists():
        if battle:
            raise FileNotFoundError(file)
        return [], []
    from contextlib import closing
    with closing(sqlite3.connect(file.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        db.execute("BEGIN")
        if battle is None:
            row = db.execute("SELECT battle_id FROM battles WHERE finished_at IS NOT NULL "
                             "ORDER BY finished_at DESC LIMIT 1").fetchone()
            if not row:
                return [], []
            battle = row[0]
        result = db.execute("SELECT quality,version_id,variant,stars,damage,params_json,"
                            "dropped_events FROM battles WHERE battle_id=?", (battle,)).fetchone()
        if not result:
            raise ValueError("Unknown battle")
        quality, version, variant, stars, damage, params, dropped = result
        events = [f"{battle} / v{version} {variant} / {quality} / stars {stars} / damage {damage}",
                  f"Settings {params} / dropped events {dropped}"]
        events.extend(f"{ms}ms {kind} {name} {details}" for ms, kind, name, details in
                      db.execute("SELECT elapsed_ms,category,action,details_json FROM decisions "
                                 "WHERE battle_id=? ORDER BY sequence", (battle,)))
        versions = [f"Context {ctx} {action} v{old} -> v{new}" for ctx, action, old, new in
                    db.execute("SELECT context_id,action,old_version_id,new_version_id "
                               "FROM policy_changes ORDER BY id DESC LIMIT 30")]
        versions.extend(f"Context {ctx} {kind} v{base} vs v{test} / {n} complete pairs"
                        for ctx, kind, base, test, n in db.execute(
                            "SELECT context_id,kind,baseline_id,candidate_id,complete_pairs "
                            "FROM experiments WHERE status='open' ORDER BY id DESC LIMIT 30"))
        return events, versions


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("path", type=Path, help="Farm's star_learner.json")
    parser.add_argument("--watch", action="store_true")
    parser.add_argument("--agents", action="store_true", help="Enable local Orca review worktrees")
    parser.add_argument("--replay", help="Print events for a specific battle ID")
    args = parser.parse_args()
    if args.replay:
        print(json.dumps(replay(args.path.parent, args.replay)[0], indent=2))
        return
    while True:
        try:
            print(cycle(args.path, agents=args.agents), flush=True)
        except (ValueError, KeyError, OSError, sqlite3.Error, TypeError) as exc:
            if not args.watch:
                raise
            print("Waiting for valid battle data:", exc, flush=True)
        if not args.watch:
            break
        time.sleep(60)


if __name__ == "__main__":
    main()
