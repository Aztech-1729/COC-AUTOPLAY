"""Goal-driven loot, upgrade deficit, and safe wall-dump planner.

Computes an account's farming posture directly from its latest ``village.json``
export and storage capacities so accounts with full storages and busy builders
stop burning wasted 0-star raids, while surplus Gold/Elixir above the locked
hero/upgrade reserve can be dumped safely into walls.
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any


@dataclass(frozen=True)
class StorageState:
    gold: int = 0
    elixir: int = 0
    dark: int = 0
    gold_max: int = 0
    elixir_max: int = 0
    dark_max: int = 0

    def fill_ratio(self, kind: str) -> float:
        cur = max(0, int(getattr(self, kind, 0)))
        cap = max(0, int(getattr(self, f"{kind}_max", 0)))
        if cap <= 0:
            return 0.0
        return min(1.0, cur / cap)

    @property
    def all_known_full(self) -> bool:
        known = [k for k in ("gold", "elixir", "dark") if getattr(self, f"{k}_max", 0) > 0]
        if not known:
            return False
        return all(self.fill_ratio(k) >= 0.98 for k in known)


@dataclass(frozen=True)
class LootPlan:
    should_pause_raids: bool
    reason: str
    focus_resource: str  # "dark", "elixir", "gold", or "balanced"
    min_gold: int
    min_elixir: int
    min_dark: int
    wall_dump_gold: int
    wall_dump_elixir: int
    next_ready_seconds: int | None


def count_active_and_soonest(village_data: dict[str, Any]) -> tuple[int, int | None]:
    """Return ``(active_non_helper_upgrades, soonest_timer_seconds)`` from village export JSON."""
    active = 0
    soonest: int | None = None
    for section in ("heroes", "buildings", "traps", "units", "spells", "pets"):
        items = village_data.get(section)
        if not isinstance(items, list):
            continue
        for item in items:
            if not isinstance(item, dict):
                continue
            timer = int(item.get("timer") or 0)
            if timer > 0:
                active += 1
                if soonest is None or timer < soonest:
                    soonest = timer
    return active, soonest


def plan_account_loot(
    storage: StorageState,
    *,
    hero_only: bool = True,
    total_builders: int = 5,
    active_upgrades: int = 0,
    soonest_timer_seconds: int | None = None,
    base_min_gold: int = 250_000,
    base_min_elixir: int = 250_000,
    base_min_dark: int = 4_000,
    next_hero_dark_cost: int = 0,
    reserve_gold: int = 1_500_000,
    reserve_elixir: int = 1_500_000,
    wall_dump_threshold: float = 0.90,
) -> LootPlan:
    """Compute a safe, goal-driven loot and wall-dump plan for one account."""
    free_builders = max(0, total_builders - active_upgrades)

    if storage.all_known_full and free_builders == 0:
        return LootPlan(
            should_pause_raids=True,
            reason="All storages full and all builders busy",
            focus_resource="none",
            min_gold=0,
            min_elixir=0,
            min_dark=0,
            wall_dump_gold=0,
            wall_dump_elixir=0,
            next_ready_seconds=soonest_timer_seconds,
        )

    # Safe wall-dump surplus: only spend above locked reserve when storage >= threshold.
    dump_gold = 0
    dump_elixir = 0
    if storage.fill_ratio("gold") >= wall_dump_threshold:
        dump_gold = max(0, storage.gold - reserve_gold)
    if storage.fill_ratio("elixir") >= wall_dump_threshold:
        dump_elixir = max(0, storage.elixir - reserve_elixir)

    gold_full = storage.fill_ratio("gold") >= 0.98
    elixir_full = storage.fill_ratio("elixir") >= 0.98
    dark_full = storage.fill_ratio("dark") >= 0.98

    if hero_only and not dark_full:
        # Prioritize dark elixir for hero upgrades; drop gold/elixir minimums when those bars are full.
        deficit = max(0, next_hero_dark_cost - storage.dark) if next_hero_dark_cost > 0 else 0
        target_dark = base_min_dark if deficit == 0 else min(max(base_min_dark, deficit // 2), 12_000)
        return LootPlan(
            should_pause_raids=False,
            reason="Hero-only dark push" if deficit == 0 else f"Farming {deficit:,} dark for next hero",
            focus_resource="dark",
            min_gold=0 if gold_full else min(base_min_gold, 100_000),
            min_elixir=0 if elixir_full else min(base_min_elixir, 100_000),
            min_dark=target_dark,
            wall_dump_gold=dump_gold,
            wall_dump_elixir=dump_elixir,
            next_ready_seconds=soonest_timer_seconds,
        )

    if gold_full and elixir_full and not dark_full:
        return LootPlan(
            should_pause_raids=False,
            reason="Gold/Elixir full — hunting dark elixir only",
            focus_resource="dark",
            min_gold=0,
            min_elixir=0,
            min_dark=base_min_dark,
            wall_dump_gold=dump_gold,
            wall_dump_elixir=dump_elixir,
            next_ready_seconds=soonest_timer_seconds,
        )

    focus = "balanced"
    if storage.fill_ratio("dark") < min(storage.fill_ratio("gold"), storage.fill_ratio("elixir")):
        focus = "dark"
    elif storage.fill_ratio("gold") < storage.fill_ratio("elixir"):
        focus = "gold"
    elif storage.fill_ratio("elixir") < storage.fill_ratio("gold"):
        focus = "elixir"

    return LootPlan(
        should_pause_raids=False,
        reason="Balanced farming",
        focus_resource=focus,
        min_gold=0 if gold_full else base_min_gold,
        min_elixir=0 if elixir_full else base_min_elixir,
        min_dark=0 if dark_full else base_min_dark,
        wall_dump_gold=dump_gold,
        wall_dump_elixir=dump_elixir,
        next_ready_seconds=soonest_timer_seconds,
    )
