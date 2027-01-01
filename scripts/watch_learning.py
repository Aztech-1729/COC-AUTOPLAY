"""Watch completed battles for each farm in this checkout. Never starts an emulator."""
from pathlib import Path
import argparse
import os
import json
import sqlite3
import time

from scripts.learning_loop import cycle


def vision_check(root, now):
    """Start only on a complete, verified dataset. Rate-limit expensive jobs."""
    from farmbot import autotrain
    info = autotrain.readiness()
    marker = root / "evolution-training.json"
    last = json.loads(marker.read_text()) if marker.exists() else {}
    if info["ready_to_train"] and now - last.get("at", 0) >= 86400:
        result = autotrain.run_cycle(dry_run=False, promote=True)
        if result.get("started"):
            from scripts.learning_loop import atomic
            atomic(marker, {"at": now, "verified": info["verified_new"]})
            return "Training candidate / promotion requires validation gates"
    return (f"Verified {info['verified_new']}/{info['min_verified_new']} / "
            f"CUDA ready {info['cuda_ready']} / running {info['running']}")


def watch(root, agents=False, once=False, train=False):
    seen = {}
    next_check = 0
    while True:
        if train and time.time() >= next_check:
            next_check = time.time() + 3600
            try:
                os.environ["COC_VISION_STATUS"] = vision_check(root, time.time())
                print(os.environ["COC_VISION_STATUS"], flush=True)
                seen.clear()
            except (RuntimeError, OSError, ValueError, ImportError, KeyError) as exc:
                print("Vision check failed", exc, flush=True)
        files = [root / "evolution.sqlite3", *(root / "instances").glob("*/evolution.sqlite3")]
        for db in files:
            if not db.is_file():
                continue
            try:
                wal = db.with_suffix(".sqlite3-wal")
                stamp = (db.stat().st_mtime_ns, wal.stat().st_mtime_ns if wal.exists() else 0)
                if stamp == seen.get(db):
                    continue
                print(cycle(db.with_name("star_learner.json"), agents=agents), flush=True)
                seen[db] = stamp
            except (sqlite3.Error, OSError, ValueError, KeyError, TypeError) as exc:
                print("Cannot refresh", db, exc, flush=True)
        if once:
            break
        time.sleep(30)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--agents", action="store_true")
    parser.add_argument("--once", action="store_true")
    parser.add_argument("--train", action="store_true")
    args = parser.parse_args()
    print("Watching local evolution databases in", os.getcwd(), flush=True)
    watch(Path.cwd(), agents=args.agents, once=args.once, train=args.train)
