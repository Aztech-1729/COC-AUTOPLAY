import json
import sqlite3
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from types import SimpleNamespace

import pytest

from farmbot import evolution, learner, result
from farmbot.config import Config
from farmbot.tactical_vision import DefenseScan, Detection
from farmbot.tasks import attack
from conftest import SimulatedBattle, blank_screen, draw_button, draw_loot


ARCH = "th14+|wide|core|air"


def rows(path, sql, values=()):
    with closing(sqlite3.connect(path)) as db:
        db.row_factory = sqlite3.Row
        return [dict(row) for row in db.execute(sql, values)]


def start(path, *, account="local", match="matched", tunable=("th_weight_mult",), archetype=ARCH):
    return evolution.Store(path).begin(
        account=account, match_key=match, archetype=archetype, objective="max_stars",
        seed_arm="balanced_th", seed_params=learner.TACTICAL_ARMS["balanced_th"], tunable=tunable,
    )


def assignment(path, episode):
    return rows(path, "SELECT * FROM battle_results WHERE battle_id = ?", (episode.battle_id,))[0]


def complete(episode, reward):
    episode.finish(quality="complete", stars=1, damage=60, reward=reward)


def pair(path, baseline, candidate, **kwargs):
    first, second = None, None
    for _ in range(2):
        episode = start(path, **kwargs)
        assigned = assignment(path, episode)
        if first is None:
            first = assigned
        else:
            second = assigned
        reward = {"baseline": baseline, "candidate": candidate}[assigned["variant"]]
        if reward is None:
            episode.finish(quality="partial_result", stars=1, failures=["partial_result"])
        else:
            complete(episode, reward)
    assert first["pair_id"] == second["pair_id"]
    assert first["context_id"] == second["context_id"]
    assert first["variant"] != second["variant"]
    return first, second


def test_durable_wal_timeline_and_idempotent_finish(tmp_path):
    path = tmp_path / "evolution.sqlite3"
    episode = start(path, tunable=())
    episode.event("tactics", "entry", sides=["ne"])
    episode.checkpoint()
    episode.checkpoint()
    assert assignment(path, episode)["quality"] == "pending"
    assert rows(path, "SELECT action FROM decision_timeline ORDER BY sequence") == [
        {"action": "assigned"}, {"action": "entry"},
    ]
    episode.event("deployment", "wave", points=[[10, 40]])
    episode.event("spell", "live_cast", role="rage")
    complete(episode, 0.3)
    evolution.Store(path).finish(episode, quality="interrupted")
    next_episode = start(path, tunable=())
    assert next_episode.battle_id != episode.battle_id
    assert rows(path, "PRAGMA user_version") == [{"user_version": 1}]
    assert rows(path, "PRAGMA journal_mode") == [{"journal_mode": "wal"}]
    assert rows(path, "PRAGMA foreign_key_check") == []
    assert assignment(path, episode)["reward"] == 0.3
    timeline = rows(path, "SELECT * FROM decision_timeline WHERE battle_id = ? ORDER BY sequence", (episode.battle_id,))
    assert [row["category"] for row in timeline] == ["tactics", "tactics", "deployment", "spell", "result"]
    assert [row["sequence"] for row in timeline] == list(range(5))
    assert [row["elapsed_ms"] for row in timeline] == sorted(row["elapsed_ms"] for row in timeline)
    assert json.loads(timeline[2]["details_json"]) == {"points": [[10, 40]]}


def test_matching_and_expiry_survive_restart(tmp_path, monkeypatch):
    path = tmp_path / "evolution.sqlite3"
    now = [1_000_000]
    monkeypatch.setattr(evolution.time, "time", lambda: now[0])
    monkeypatch.setattr(evolution.secrets, "choice", lambda variants: variants[1])
    first = start(path)
    concurrent = start(path)
    other_account = start(path, account="other")
    other_context = start(path, match="different")
    original = assignment(path, first)
    assert original["variant"] == "candidate"
    assert assignment(path, concurrent)["variant"] == "incumbent"
    assert assignment(path, other_account)["pair_id"] != original["pair_id"]
    assert assignment(path, other_context)["pair_id"] != original["pair_id"]
    complete(first, 0.8)
    now[0] += evolution.PAIR_TTL - 1
    mate = start(path)
    assert assignment(path, mate)["variant"] == "baseline"
    assert assignment(path, mate)["pair_id"] == original["pair_id"]
    now[0] += 2
    fresh = start(path)
    assert assignment(path, fresh)["pair_id"] != original["pair_id"]
    complete(mate, 0.1)
    assert assignment(path, mate)["quality"] == "interrupted"
    assert assignment(path, mate)["reward"] is None
    assert rows(path, "SELECT difference FROM matched_results WHERE pair_id = ?", (original["pair_id"],)) == [
        {"difference": None}
    ]


def test_concurrent_writers_keep_unique_battles_and_one_pair(tmp_path):
    path = tmp_path / "evolution.sqlite3"
    with ThreadPoolExecutor(max_workers=4) as pool:
        episodes = list(pool.map(lambda _: start(path), range(12)))
        list(pool.map(lambda episode: complete(episode, 0.5), episodes))
    battles = rows(path, "SELECT battle_id, reward, pair_id FROM battles")
    assert len({row["battle_id"] for row in battles}) == 12
    assert all(row["reward"] == 0.5 for row in battles)
    assert sum(row["pair_id"] is not None for row in battles) == 1
    mate = start(path)
    complete(mate, 0.5)
    assert rows(path, "SELECT difference FROM matched_results") == [{"difference": 0.0}]


def test_conservative_gate_ignores_incomplete_and_small_advantages(tmp_path):
    path = tmp_path / "evolution.sqlite3"
    for _ in range(24):
        pair(path, None, 1.0)
        pair(path, 0.50, 0.51)
    [trial] = rows(path, "SELECT * FROM experiments")
    assert trial["complete_pairs"] == 24
    assert trial["pairs"] == 48
    assert trial["benefit_e"] < 1
    assert trial["status"] == "open"
    assert rows(path, "SELECT * FROM policy_changes") == []
    assert len(rows(path, "SELECT * FROM battles WHERE reward IS NULL AND quality = 'partial_result'")) == 24


def test_promotes_mutation_and_rolls_back_with_fresh_holdouts(tmp_path):
    path = tmp_path / "evolution.sqlite3"
    for _ in range(evolution.MIN_PAIRS - 1):
        pair(path, 0.0, 1.0)
    assert rows(path, "SELECT * FROM policy_changes") == []
    pair(path, 0.0, 1.0)
    [promotion] = rows(path, "SELECT * FROM policy_changes")
    assert promotion["action"] == "promote"
    [first_version, promoted] = rows(path, "SELECT * FROM policy_versions ORDER BY id")
    params = json.loads(promoted["params_json"])
    assert promoted["parent_id"] == first_version["id"]
    assert params not in learner.TACTICAL_ARMS.values()
    assert all(low <= params[key] <= high for key, (low, high, _) in evolution.BOUNDS.items())
    for _ in range(evolution.MONITOR_GUARD):
        pair(path, 1.0, 0.0)
    promotion, rollback = rows(path, "SELECT * FROM policy_changes ORDER BY id")
    assert rollback["action"] == "rollback"
    assert rollback["old_version_id"] == promotion["new_version_id"]
    assert rollback["new_version_id"] == promotion["old_version_id"]
    assert rows(path, "SELECT incumbent_id FROM contexts") == [{"incumbent_id": first_version["id"]}]
    challenger = start(path)
    assert assignment(path, challenger)["pair_id"] is not None
    [next_version] = rows(path, "SELECT * FROM policy_versions WHERE id > ?", (promoted["id"],))
    assert next_version["parent_id"] == first_version["id"]
    assert json.loads(next_version["params_json"])["th_weight_mult"] < 1.0


def test_later_candidate_mutates_promoted_version(tmp_path):
    path = tmp_path / "evolution.sqlite3"
    for _ in range(evolution.MIN_PAIRS):
        pair(path, 0, 1)
    for _ in range(evolution.MONITOR_GUARD):
        pair(path, 0.5, 0.5)
    start(path)
    root, promoted, next_version = rows(path, "SELECT * FROM policy_versions ORDER BY id")
    assert promoted["parent_id"] == root["id"]
    assert next_version["parent_id"] == promoted["id"]
    assert json.loads(next_version["params_json"])["th_weight_mult"] == 1.24


def test_sharing_requires_opt_in_and_only_orders_local_proposals(tmp_path, monkeypatch):
    shared = tmp_path / "shared.sqlite3"
    monkeypatch.setenv("COC_EVOLUTION_SHARED_DB", str(shared))
    monkeypatch.delenv("COC_EVOLUTION_SHARE", raising=False)
    cfg = Config()
    cfg.home = tmp_path
    cfg.attack.objective = "max_stars"
    seed = learner.TACTICAL_ARMS["balanced_th"]

    def begin():
        return learner.begin_evolution(cfg, location=cfg, archetype=ARCH, match=("private army",),
                                       seed_arm="balanced_th", seed_params=seed, tunable={"th_weight_mult"})

    assert begin() is not None
    assert not shared.exists()
    monkeypatch.setenv("COC_EVOLUTION_SHARE", "1")
    cfg.profiles.active = "Private Account One"
    local = tmp_path / "evolution.sqlite3"
    # Simulate a strong trial favoring the negative proposal in the first profile.
    for proposal in (False, True):
        for _ in range(evolution.MIN_PAIRS):
            for _ in range(2):
                episode = begin()
                variant = assignment(local, episode)["variant"]
                complete(episode, float((variant == "candidate") == proposal))
    assert rows(shared, "SELECT * FROM context_hints") == [{
        "context": f"max_stars|{ARCH}", "parameter": "th_weight_mult", "direction": -1, "promotions": 1,
    }]
    assert rows(shared, "SELECT name FROM sqlite_master WHERE type = 'table'") == [{"name": "context_hints"}]
    cfg.profiles.active = "Private Account Two"
    new = begin()
    assigned = assignment(local, new)
    [new_context] = rows(local, "SELECT * FROM contexts WHERE id = ?", (assigned["context_id"],))
    [trial] = rows(local, "SELECT * FROM experiments WHERE context_id = ?", (assigned["context_id"],))
    assert trial["baseline_id"] == new_context["incumbent_id"]
    assert trial["complete_pairs"] == 0
    [candidate] = rows(local, "SELECT * FROM policy_versions WHERE id = ?", (trial["candidate_id"],))
    assert candidate["direction"] == -1
    assert evolution.shared_context("max_stars", "th14+|wide|core|player name") is None


@pytest.mark.parametrize(
    "status,stars,damage,taken,quality",
    [
        ("missing_result", None, None, 0.9, "missing_result"),
        ("unstable_result", 2, 60, 0.9, "unstable_result"),
        ("stable", 2, None, 0.9, "partial_result"),
        ("stable", 2, 40, 0.9, "invalid_result"),
        ("stable", 2, 60, None, "missing_loot"),
        ("stable", 3, 100, 0.9, "complete"),
    ],
)
def test_result_quality_never_scores_partial_observations(status, stars, damage, taken, quality):
    actual, reward = learner.evolution_outcome(objective="farming", status=status, stars=stars,
                                               damage=damage, taken=taken, loot_required=True)
    assert actual == quality
    assert (reward is not None) == (quality == "complete")


def test_attack_result_integration_and_legacy_compatibility(tmp_path, monkeypatch):
    monkeypatch.delenv("COC_EVOLUTION", raising=False)
    cfg = Config()
    cfg.home = tmp_path
    game = SimpleNamespace(learner_arch=ARCH, learner_choice="balanced_th", last_result=result.Result(2, None),
                           unspent_spells_end=2)
    assert not learner.evolution_enabled()
    attack._finalize_battle_learning(game, cfg, 0.5)
    assert learner.BattleLearner(learner.learner_path(cfg)).summary()["total_episodes"] == 1
    path = tmp_path / "evolution.sqlite3"
    assert not path.exists()

    monkeypatch.setenv("COC_EVOLUTION", "1")
    assert learner.evolution_enabled()
    episode = start(path)
    game._evolution_enabled = True
    game._evolution_episode = episode
    game._evolution_loot_required = False
    game.screen = object()
    game.vision = SimpleNamespace(font=lambda name: object())
    game.wait = lambda *args, **kw: None
    game.refresh = lambda: game.screen
    observed = iter(result.Result(2, damage) for damage in (50, 51, 52, 53, 54, 55))
    monkeypatch.setattr(result, "read", lambda *args: next(observed))
    attack._record_cast(game, "rage", (4, 5))
    assert attack.read_result(game) == result.Result(2, 55)
    attack._persist_evolution(game, cfg, None, game._evolution_result_quality)
    attack._finalize_battle_learning(game, cfg, None)
    battle = assignment(path, episode)
    assert battle["quality"] == "unstable_result"
    assert battle["reward"] is None
    assert json.loads(battle["failures_json"]) == ["spells_unused", "unstable_result"]
    assert learner.BattleLearner(learner.learner_path(cfg)).summary()["total_episodes"] == 1

    episode = start(path)
    game._evolution_episode = episode
    monkeypatch.setattr(result, "read", lambda *args: result.Result(3, None))
    monkeypatch.setattr(result, "anchor", lambda screen: None)
    assert attack.read_result(game) == result.Result(3, 100)
    attack._persist_evolution(game, cfg, None, game._evolution_result_quality)
    assert assignment(path, episode)["reward"] == 1.0


def test_attack_cleanup_closes_interrupted_episode(tmp_path):
    path = tmp_path / "evolution.sqlite3"
    episode = start(path)
    game = SimpleNamespace(_evolution_enabled=True, _evolution_episode=episode)

    @attack._with_stream_cleanup
    def interrupted(game):
        attack._evolution_event(game, "deployment", "wave", points=[[2, 3]])
        raise RuntimeError("offline interruption")

    with pytest.raises(RuntimeError, match="offline interruption"):
        interrupted(game)
    assert assignment(path, episode)["quality"] == "interrupted"
    assert game._evolution_episode is None
    assert rows(path, "SELECT action FROM decisions ORDER BY sequence") == [
        {"action": "assigned"}, {"action": "wave"}, {"action": "interrupted"},
    ]


def test_enabled_simulated_attack_uses_assignment_and_records_deployments(make_game, tmp_path, monkeypatch):
    monkeypatch.setenv("COC_EVOLUTION", "1")
    monkeypatch.delenv("COC_EVOLUTION_SHARE", raising=False)
    army = SimulatedBattle([("troop", 11), ("troop", 2)])

    def screen(_device):
        image = blank_screen()
        draw_loot(image, 200, 300)
        draw_button(image, "buttons/next", 1700, 620)
        army.draw(image)
        return image

    game, _ = make_game(screen, on_tap=army.tap)
    cfg = Config()
    cfg.home = tmp_path
    cfg.attack.objective = "max_stars"
    cfg.attack.tactical_funnel = False
    cfg.attack.training_capture = False
    scan = DefenseScan(
        (Detection("townhall", 0.9, (980, 365, 1010, 395), (995, 380)),),
        10.0, "test", (2000, 920),
    )
    monkeypatch.setattr(attack.tactical_vision, "scan_base", lambda *args, **kwargs: scan)
    monkeypatch.setattr(evolution.secrets, "choice", lambda sides: "candidate")
    path = tmp_path / "evolution.sqlite3"

    def finish(game, cfg, *args):
        episode = game._evolution_episode
        battle = assignment(path, episode)
        assert battle["variant"] == "candidate"
        assert game.learner_params == json.loads(battle["params_json"])
        assert game.learner_params["th_weight_mult"] == 1.12
        game.last_result = result.Result(2, 80)
        attack._persist_evolution(game, cfg, None, "stable")

    monkeypatch.setattr(attack, "finish_battle", finish)
    attack.attack(game, cfg)
    assert sum(card["count"] for card in army.cards) == 0
    [battle] = rows(path, "SELECT * FROM battle_results")
    assert battle["quality"] == "complete"
    assert battle["reward"] == pytest.approx(0.672)
    categories = {row["category"] for row in rows(path, "SELECT category FROM decision_timeline")}
    assert {"tactics", "deployment", "result"} <= categories
    assert not learner.learner_path(cfg).exists()


@pytest.mark.parametrize("objective", ["farming", "balanced"])
def test_star_bonus_with_scout_loot_scores_without_end_loot(objective):
    from farmbot.config import Config
    from farmbot.tasks import attack

    cfg = Config()
    cfg.attack.objective = objective
    target = attack.Loot(600000, 600000, 5000)
    for stars_only in (True, False):
        required = attack._requires_loot(cfg, target, stars_only)
        assert required is not stars_only
        quality, score = learner.evolution_outcome(
            objective=objective, status="stable", stars=2, damage=89,
            taken=None, loot_required=required,
        )
        if stars_only:
            assert quality == "complete" and 0 < score < 1
        else:
            assert (quality, score) == ("missing_loot", None)


def test_normalized_farming_pairs_different_loot_offers(make_game, tmp_path, monkeypatch):
    monkeypatch.setenv("COC_EVOLUTION", "1")
    monkeypatch.delenv("COC_EVOLUTION_SHARE", raising=False)
    scan = DefenseScan((Detection("townhall", .9, (980, 365, 1010, 395), (995, 380)),),
                       10., "test", (2000, 920))
    monkeypatch.setattr(attack.tactical_vision, "scan_base", lambda *a, **kw: scan)

    def finish(game, cfg, *args):
        game.last_result = result.Result(2, 80)
        attack._persist_evolution(game, cfg, .75, "stable")

    monkeypatch.setattr(attack, "finish_battle", finish)
    for gold in (500_000, 1_500_000):
        army = SimulatedBattle([("troop", 11), ("troop", 2)])

        def screen(_device, army=army):
            image = blank_screen()
            draw_loot(image, 200, 300)
            draw_button(image, "buttons/next", 1700, 620)
            army.draw(image)
            return image

        game, _ = make_game(screen, on_tap=army.tap)
        cfg = Config()
        cfg.home = tmp_path
        cfg.attack.objective = "farming"
        cfg.attack.placement = "tactical"
        cfg.attack.tactical_ai = True
        cfg.attack.tactical_funnel = False
        cfg.attack.training_capture = False
        attack.attack(game, cfg, target=attack.Loot(gold, 500_000, 0))
    path = tmp_path / "evolution.sqlite3"
    assert rows(path, "SELECT complete_pairs FROM experiments") == [{"complete_pairs": 1}]
    assert not rows(path, "SELECT * FROM policy_changes")
