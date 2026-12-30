"""Tests for the goal-driven loot and safe wall-dump planner."""

from __future__ import annotations

from farmbot.planner import StorageState, count_active_and_soonest, plan_account_loot


def test_pauses_raids_when_all_storages_full_and_all_builders_busy():
    storage = StorageState(gold=18_000_000, elixir=18_000_000, dark=300_000,
                           gold_max=18_000_000, elixir_max=18_000_000, dark_max=300_000)
    plan = plan_account_loot(storage, total_builders=5, active_upgrades=5, soonest_timer_seconds=7200)
    assert plan.should_pause_raids is True
    assert plan.focus_resource == "none"
    assert plan.wall_dump_gold == 0
    assert plan.next_ready_seconds == 7200


def test_hero_only_drops_full_gold_elixir_and_hunts_dark_deficit():
    storage = StorageState(gold=18_000_000, elixir=18_000_000, dark=120_000,
                           gold_max=18_000_000, elixir_max=18_000_000, dark_max=300_000)
    plan = plan_account_loot(storage, hero_only=True, total_builders=5, active_upgrades=4,
                             next_hero_dark_cost=140_000, reserve_gold=2_000_000, reserve_elixir=2_000_000)
    assert plan.should_pause_raids is False
    assert plan.focus_resource == "dark"
    assert plan.min_gold == 0
    assert plan.min_elixir == 0
    assert plan.min_dark == 10_000
    assert plan.wall_dump_gold == 16_000_000
    assert plan.wall_dump_elixir == 16_000_000


def test_wall_dump_stays_zero_below_threshold():
    storage = StorageState(gold=10_000_000, elixir=10_000_000, dark=50_000,
                           gold_max=18_000_000, elixir_max=18_000_000, dark_max=300_000)
    plan = plan_account_loot(storage, hero_only=False, total_builders=5, active_upgrades=2)
    assert plan.wall_dump_gold == 0
    assert plan.wall_dump_elixir == 0
    assert plan.focus_resource == "dark"


def test_count_active_and_soonest_scans_village_sections():
    data = {
        "heroes": [{"data": 28000000, "lvl": 42, "timer": 3600}],
        "buildings": [{"data": 1000000, "lvl": 13, "timer": 0}, {"data": 1000070, "lvl": 2, "timer": 900}],
        "units": [{"data": 4000006, "lvl": 6, "timer": 7200}],
    }
    assert count_active_and_soonest(data) == (3, 900)
