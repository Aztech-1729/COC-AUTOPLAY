"""Focused tests for starbonus dim handling, planner logging, darkelixir scoring, and event-chest Skip."""

from __future__ import annotations

from datetime import datetime
from pathlib import Path
from types import SimpleNamespace

import cv2
import numpy as np
import pytest

from farmbot import darkelixir, starbonus
from farmbot.bot import Bot
from farmbot.config import Config
from farmbot.game import Game, T
from farmbot.tasks import village
from farmbot.tasks.search import Loot
from farmbot.townhall import Village
from farmbot.vision import Match, TemplateLibrary, Vision

SCRATCH_DIR = Path(r"C:\Users\Ayaz ahmed\.gemini\antigravity\brain\47bcfc65-b3de-4d48-a256-74ce05a7cbad\scratch")
TEMPLATES_DIR = Path(__file__).resolve().parent.parent / "templates"


def _synthetic_star_game(
    star_bgrs: list[tuple[int, int, int]],
    *,
    battle_bgr: tuple[int, int, int] = (255, 255, 255),
) -> Game:
    screen = np.zeros((920, 1177, 3), dtype=np.uint8)
    battle = Match("buttons/battle/battle_sword", 85, 883, 0.98, 95, 20)
    screen[battle.y - 10 : battle.y + 10, battle.x - 47 : battle.x + 48] = battle_bgr
    xs = [34, 60, 85, 111, 137]
    star_matches = []
    for x, bgr in zip(xs, star_bgrs):
        y = 752
        screen[y - 5 : y + 6, x - 5 : x + 6] = bgr
        star_matches.append(Match("icons/star_bonus", x, y, 0.99, 22, 22))

    class _FakeGame:
        size = (1177, 920)

        def has(self, name):
            return name in (T.STAR_BONUS, T.BATTLE)

        def find(self, name, region=None):
            return battle if name == T.BATTLE else None

        def find_all(self, name, region=None):
            return list(star_matches) if name == T.STAR_BONUS else []

        def _current(self):
            return screen

    return _FakeGame()  # type: ignore[return-value]


@pytest.mark.parametrize(
    "star_bgrs, battle_bgr, expected",
    [
        # Undimmed 5 earned white stars.
        ([(254, 253, 250)] * 5, (255, 255, 255), 5),
        # 50%-dimmed 5 earned white stars (Confirm Exit modal overlay).
        ([(127, 127, 125)] * 5, (128, 128, 128), 5),
        # 50%-dimmed 0 earned old-grey stars must still read 0.
        ([(42, 46, 46)] * 5, (128, 128, 128), 0),
        # 50%-dimmed 3 earned white + 1 brown + 1 olive-gold.
        ([(127, 127, 125)] * 3 + [(36, 40, 45), (27, 46, 60)], (128, 128, 128), 3),
        # Undimmed 0 earned brown + gold + old-grey mix.
        ([(72, 79, 90), (55, 92, 119), (85, 92, 91), (72, 79, 90), (55, 92, 119)], (255, 255, 255), 0),
        # Degenerate very-dark Battle patch falls back safely to absolute EARNED_LIGHT.
        ([(20, 20, 20)] * 5, (20, 20, 20), 0),
    ],
)
def test_starbonus_read_handles_dimmed_and_undimmed_strips(star_bgrs, battle_bgr, expected):
    assert starbonus.read(_synthetic_star_game(star_bgrs, battle_bgr=battle_bgr)) == starbonus.Stars(expected, 5)


@pytest.mark.parametrize(
    "filename",
    ["rehaan_home_clean.png", "rehaan_home_final.png", "rehaan_live_audit.png"],
)
def test_starbonus_read_on_rehaan_screenshots_consistent(filename):
    path = SCRATCH_DIR / filename
    if not path.exists() or not TEMPLATES_DIR.exists():
        pytest.skip(f"{path} not available")
    img = cv2.imread(str(path))
    assert img is not None
    vis = Vision(TemplateLibrary(TEMPLATES_DIR))
    game = Game(SimpleNamespace(screenshot=lambda: img), vis)
    game.refresh()
    # All 5 stars on Rehaan's strip are white (earned), undimmed in clean and 50%-dimmed in final/live_audit.
    assert starbonus.read(game) == starbonus.Stars(5, 5)


def test_log_goal_plan_reports_focus_deficit_and_wall_dump_without_mutating_config(caplog):
    cfg = Config()
    cfg.storage.gold = 18_000_000
    cfg.storage.elixir = 18_000_000
    cfg.storage.dark = 300_000
    cfg.upgrade.enabled = True
    cfg.upgrade.heroes = True
    cfg.upgrade.buildings = False
    cfg.upgrade.start_dark = 140_000
    cfg.walls.keep_gold = 0.2
    cfg.walls.keep_elixir = 0.2
    cfg.search.min_gold = 250_000
    cfg.search.min_elixir = 250_000
    cfg.search.min_dark = 4_000
    before_dump = repr(cfg)

    now = datetime(2026, 12, 30, 12, 0, 0)
    bot = Bot(SimpleNamespace(screen=None), cfg, now=lambda: now)
    bot.village = Village(
        town_hall=13,
        builders=6,
        finishing={1000000: (int(now.timestamp()) + 3600,)},
    )

    assert bot._log_goal_plan(None) is None
    with caplog.at_level("INFO"):
        plan = bot._log_goal_plan(Loot(17_500_000, 17_000_000, 120_000))
    assert plan is not None
    assert plan.focus_resource == "dark"
    assert plan.wall_dump_gold == 13_900_000
    assert plan.wall_dump_elixir == 13_400_000
    assert "focus=dark" in caplog.text
    assert "hero_deficit=20,000" in caplog.text
    assert "wall_dump=(gold=13,900,000, elixir=13,400,000)" in caplog.text
    assert repr(cfg) == before_dump


def test_log_goal_plan_returns_none_without_storage_sizes():
    bot = Bot(SimpleNamespace(screen=None), Config())
    assert bot._log_goal_plan(Loot(1_000_000, 1_000_000, 10_000)) is None


def test_darkelixir_constants_and_score_match():
    assert darkelixir.LOW_LIKENESS == 0.56
    assert darkelixir.NEAR_COLOUR == 15.0
    assert darkelixir.COLOUR_COST == 0.006
    assert darkelixir.FAR_COLOUR == 45.0
    assert darkelixir.BODY == (0.45, 0.75, 0.25, 0.75)
    assert darkelixir.MIDDLE_Y == 0.449
    assert darkelixir.HALF_HEIGHT == 0.436

    assert darkelixir.score_match(0.55, 0.0) is None
    assert darkelixir.score_match(0.80, 10.0) == pytest.approx(0.80)
    assert darkelixir.score_match(0.80, 15.0) == pytest.approx(0.80)
    assert darkelixir.score_match(0.80, 35.0) == pytest.approx(0.80 - 20.0 * 0.006)
    assert darkelixir.score_match(0.80, 45.0) == pytest.approx(0.80 - 30.0 * 0.006)
    assert darkelixir.score_match(0.80, 45.1) is None


def test_darkelixir_body_patch_mean_colour_and_diamond():
    img = np.zeros((100, 80, 4), dtype=np.uint8)
    # Fill central body region (y 45..75, x 20..60) with half transparent noise and half solid dark purple.
    img[45:75, 20:40] = (255, 255, 255, 0)  # ignored due to alpha=0
    img[45:75, 40:60] = (60, 20, 40, 255)
    body = darkelixir.body_patch(img)
    assert body.shape == (30, 40, 4)
    col = darkelixir.mean_colour(body)
    assert col is not None
    assert np.allclose(col, [60.0, 20.0, 40.0])
    assert darkelixir.mean_colour(np.empty((0, 0, 3), dtype=np.uint8)) is None
    assert darkelixir.in_diamond((430, 300), (860, 672))
    assert not darkelixir.in_diamond((0, 0), (860, 672))


def test_darkelixir_gracefully_returns_empty_without_templates(tmp_path):
    vis = Vision(TemplateLibrary(tmp_path))
    screen = np.zeros((672, 860, 3), dtype=np.uint8)
    assert darkelixir.find_storage(vis, screen) is None
    assert darkelixir.find_drills(vis, screen) == []
    assert darkelixir.find_all(vis, screen) == []


def test_darkelixir_rescores_colour_and_filters_decoy_and_off_diamond():
    tpl = np.full((40, 40, 3), (40, 20, 30), dtype=np.uint8)
    screen = np.zeros((672, 860, 3), dtype=np.uint8)
    # Good match near centre: exact colour.
    screen[280:320, 410:450] = (40, 20, 30)
    # Decoy near centre: far colour (BGR distance > 45).
    screen[280:320, 510:550] = (200, 180, 180)
    # Near duplicate of good match (within APART * 40 = 24 px).
    # Off-diamond match in top-left corner.
    screen[0:40, 0:40] = (40, 20, 30)

    class _Lib:
        def has(self, name):
            return name == darkelixir.STORAGES

        def get(self, name):
            return [("buildings/dark_storage/th13", tpl)]

    class _Vis:
        library = _Lib()

        def find_all(self, img, name, threshold=None):
            assert threshold == darkelixir.LOW_LIKENESS
            return [
                Match("buildings/dark_storage/th13", 430, 300, 0.85, 40, 40),
                Match("buildings/dark_storage/th13", 440, 305, 0.80, 40, 40),
                Match("buildings/dark_storage/th13", 530, 300, 0.90, 40, 40),
                Match("buildings/dark_storage/th13", 20, 20, 0.99, 40, 40),
            ]

    hits = darkelixir.find(_Vis(), screen, darkelixir.STORAGES)
    assert len(hits) == 1
    assert hits[0].point == (430, 300)
    assert hits[0].colour_distance == pytest.approx(0.0)
    assert hits[0].score == pytest.approx(0.85)


def test_open_event_chests_taps_skip_even_when_event_chest_window_matches():
    event_window = Match("buttons/event_chest", 430, 150, 0.95, 120, 110)
    skip_btn = Match("buttons/chest_skip", 790, 620, 0.95, 60, 30)
    state = {"phase": "chest", "taps": []}

    class _FakeGame:
        size = (860, 672)

        def __init__(self):
            self.now = 0.0

        def clock(self):
            return self.now

        def has(self, name):
            return name in (T.EVENT_CHEST, T.CHEST_SKIP, T.CONTINUE)

        def refresh(self):
            return None

        def find(self, name, region=None):
            if name == T.EVENT_CHEST and state["phase"] == "chest":
                return event_window
            if name == T.CHEST_SKIP and state["phase"] == "chest":
                return skip_btn
            if name == T.CONTINUE and state["phase"] == "reward":
                return Match("buttons/continue", 430, 600, 0.95, 120, 40)
            if name == T.BATTLE and state["phase"] == "home":
                return Match("buttons/battle", 85, 600, 0.95, 95, 20)
            return None

        def wait(self, seconds, exact=False):
            self.now += seconds

        def wait_for(self, name, timeout=0):
            return False

        def tap(self, x, y, jitter=0):
            state["taps"].append((x, y))
            if abs(x - skip_btn.x) <= 5 and abs(y - skip_btn.y) <= 5:
                state["phase"] = "reward"

        def click(self, name):
            if name == T.CONTINUE and state["phase"] == "reward":
                state["phase"] = "home"
                return True
            return False

        def click_when_visible(self, name, timeout=0):
            return self.click(name)

    fake = _FakeGame()
    assert village.open_event_chests(fake) == 1  # type: ignore[arg-type]
    assert (skip_btn.x, skip_btn.y) in state["taps"]
    assert state["phase"] == "home"


def test_home_after_battle_dismisses_event_chest_and_returns_home(monkeypatch):
    state = {"phase": "chest", "now": 0.0}
    game = SimpleNamespace(
        refresh=lambda: None,
        find=lambda name: Match("buttons/battle", 85, 600, 0.95, 95, 20)
        if name == T.BATTLE and state["phase"] == "home"
        else None,
        clock=lambda: state["now"],
        wait=lambda s, exact=False: state.__setitem__("now", state["now"] + s),
    )

    def _open(g):
        state["phase"] = "home"
        return 1

    monkeypatch.setattr(village, "in_chest_room", lambda g, refresh=False: state["phase"] == "chest")
    monkeypatch.setattr(village, "open_event_chests", _open)
    bot = SimpleNamespace(game=game)
    assert Bot._home_after_battle(bot, timeout=10) is True
    assert state["phase"] == "home"
