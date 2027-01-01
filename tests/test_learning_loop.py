import json
from unittest.mock import patch

from scripts import learning_loop as loop


def test_skip_partial_results_and_bad_diagnostics():
    rows = [dict(damage=100, stars=None, failures=["lost"]), dict(damage=100, stars=3, failures=["one", "one", "x;evil"])]
    assert loop.summarize(rows) == (1, 1, {"one": 1})


def test_periodic_review(tmp_path):
    path = tmp_path / "star_learner.json"
    rows = [dict(damage=100, stars=1, failures=["spells_unused"], time=str(i)) for i in range(500)]
    path.write_text(json.dumps(dict(history=rows)))
    with patch.object(loop, "review", return_value="sent") as run:
        report = loop.cycle(path)
        run.assert_not_called()
        loop.cycle(path, agents=True)
        loop.cycle(path, agents=True)
        run.assert_called_once()
        data = json.loads(report.read_text())
        assert data["agents"] == "sent"
        assert data["issues"]["spells_unused"] == 500


def test_review_does_not_run_with_insufficient_history(tmp_path):
    path = tmp_path / "star_learner.json"
    path.write_text('{"history":[]}')
    with patch.object(loop, "review") as run:
        loop.cycle(path, agents=True)
        run.assert_not_called()


def test_real_database_replay(tmp_path):
    from farmbot import evolution, learner
    store = evolution.Store(tmp_path / "evolution.sqlite3")
    def start():
        return store.begin(account="demo", match_key="example", archetype="sample",
                           objective="max_stars", seed_arm="balanced_th",
                           seed_params=learner.TACTICAL_ARMS["balanced_th"].copy(), tunable=[])
    first = start()
    first.finish(quality="complete", stars=3, damage=100, reward=1.0)
    second = start()
    second.finish(quality="interrupted")
    source = tmp_path / "star_learner.json"
    data = json.loads(loop.cycle(source).read_text())
    assert not source.exists()
    assert "1 triples" in data["status"] and "1 excluded" in data["status"]
    assert first.battle_id in loop.replay(tmp_path, first.battle_id)[0][0]
    assert second.battle_id in data["events"][0]
    assert len(json.loads((tmp_path / "evolution_dashboard.json").read_text())["history"]) == 1


def test_vision_gate_and_cooldown(tmp_path, monkeypatch):
    from scripts.watch_learning import vision_check
    from farmbot import autotrain
    info = dict(verified_new=0, min_verified_new=40, running=False, cuda_ready=False, ready_to_train=False)
    monkeypatch.setattr(autotrain, "readiness", lambda: info)
    with patch.object(autotrain, "run_cycle", return_value={"started": True}) as run:
        assert "0/40" in vision_check(tmp_path, 100000)
        run.assert_not_called()
        info.update(verified_new=45, cuda_ready=True, ready_to_train=True)
        vision_check(tmp_path, 100001)
        vision_check(tmp_path, 100002)
        run.assert_called_once_with(dry_run=False, promote=True)


def test_empty_watch_does_not_make_a_farm(tmp_path):
    from scripts.watch_learning import watch
    watch(tmp_path, agents=True, once=True)
    assert not list(tmp_path.iterdir())
