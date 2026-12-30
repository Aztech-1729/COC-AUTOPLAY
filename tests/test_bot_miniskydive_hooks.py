"""Unit tests for Phase-2 MiniSkydive hooks wired into farmbot.bot.Bot."""

from __future__ import annotations

import logging
import sqlite3
import urllib.request
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock

import cv2
import numpy as np
import pytest

from farmbot import bot as botmodule
from farmbot.config import Config
from farmbot.game import GameNotInFront, Stopped
from farmbot.history_store import HistoryStore, RollingContext
from farmbot.system2 import System2Advisor, System2Config
from farmbot.watcher import INTERRUPT_POPUP_OVERLAY, FrameWatcher, WatchInterrupted

GAME_PACKAGE = "com.supercell.clashofclans"


def _clear_miniskydive_env(monkeypatch: pytest.MonkeyPatch) -> None:
    for var in (
        "COCFARM_DISABLE_HISTORY",
        "COCFARM_FRAME_WATCHER",
        "COCFARM_VLM_URL",
        "COCFARM_VLM_MODEL",
        "COCFARM_VLM_API_KEY",
    ):
        monkeypatch.delenv(var, raising=False)


def _make_bot(
    make_game,
    monkeypatch: pytest.MonkeyPatch,
    *,
    cfg: Config | None = None,
    village_path=None,
    screen=None,
    front: str = GAME_PACKAGE,
):
    _clear_miniskydive_env(monkeypatch)
    if screen is None:
        screen = np.zeros((32, 48, 3), dtype=np.uint8)
    game, device = make_game(lambda _d: screen)
    game.screen = screen
    game.package = GAME_PACKAGE
    device.foreground_package = lambda: front
    bot = botmodule.Bot(game, cfg or Config(), village_path=village_path, notifier=Mock())
    return bot, game, device


def test_init_no_stray_history_db_without_home(make_game, monkeypatch, tmp_path):
    # Run from an empty cwd so a real repo-root history.db never masks regressions.
    monkeypatch.chdir(tmp_path)
    # Default Config() has home=None -> no DB file even with a village_path lambda.
    missing_dir = tmp_path / "does_not_exist"
    bot, _, _ = _make_bot(make_game, monkeypatch, village_path=lambda _n: missing_dir / "village.json")
    assert bot.history is None
    assert isinstance(bot.rolling, RollingContext)
    assert bot.rolling.maxlen == 16
    assert bot.system2.config.enabled is False
    assert bot.watcher is None
    assert not missing_dir.exists()
    assert not Path("history.db").exists()

    # Even with home set, a village_path under a nonexistent directory never creates dirs/DB.
    cfg = Config()
    cfg.home = tmp_path
    bot2, _, _ = _make_bot(
        make_game,
        monkeypatch,
        cfg=cfg,
        village_path=lambda _n: missing_dir / "village.json",
    )
    assert bot2.history is None
    assert not missing_dir.exists()


def test_init_opens_history_db_when_home_and_respects_disable_env(make_game, monkeypatch, tmp_path):
    cfg = Config()
    cfg.home = tmp_path
    bot, _, _ = _make_bot(make_game, monkeypatch, cfg=cfg)
    try:
        assert bot.history is not None
        assert bot.rolling is bot.history.rolling
        assert (tmp_path / "history.db").is_file()
    finally:
        if bot.history is not None:
            bot.history.close()

    disabled_dir = tmp_path / "disabled"
    disabled_dir.mkdir()
    cfg2 = Config()
    cfg2.home = disabled_dir
    _clear_miniskydive_env(monkeypatch)
    monkeypatch.setenv("COCFARM_DISABLE_HISTORY", "1")
    game, _ = make_game(lambda _d: np.zeros((10, 10, 3), dtype=np.uint8))
    bot2 = botmodule.Bot(game, cfg2, notifier=Mock())
    assert bot2.history is None
    assert not (disabled_dir / "history.db").exists()


def test_init_history_db_open_error_is_swallowed(make_game, monkeypatch, tmp_path):
    cfg = Config()
    cfg.home = tmp_path

    def boom(*_args, **_kwargs):
        raise sqlite3.OperationalError("disk full")

    _clear_miniskydive_env(monkeypatch)
    monkeypatch.setattr(botmodule, "HistoryStore", boom)
    game, _ = make_game(lambda _d: np.zeros((10, 10, 3), dtype=np.uint8))
    bot = botmodule.Bot(game, cfg, notifier=Mock())
    assert bot.history is None
    assert isinstance(bot.rolling, RollingContext)


def test_record_event_updates_rolling_and_sqlite_and_swallows_errors(make_game, monkeypatch, tmp_path):
    cfg = Config()
    cfg.home = tmp_path
    bot, _, _ = _make_bot(make_game, monkeypatch, cfg=cfg)
    assert bot.history is not None
    bot._account = "Main"
    bot._record_event("attack_done", "Attack #1 done", screen="battle", meta={"stars": 2})

    snap = bot.rolling.snapshot()
    assert len(snap) == 1
    assert snap[0]["kind"] == "attack_done"
    assert snap[0]["account"] == "Main"
    assert snap[0]["meta"] == {"stars": 2}

    bot.history.close()
    # Closed store raises RuntimeError -> swallowed, rolling still captures event.
    bot._record_event("cycle_error", "after close", screen="home")
    assert len(bot.rolling) == 2

    # SQLite/OS errors are swallowed too and still fall back to rolling.
    def fail_db(*_a, **_kw):
        raise sqlite3.OperationalError("locked")

    bot.history = SimpleNamespace(record_event=fail_db, rolling=RollingContext(maxlen=16))
    bot._record_event("game_restart", "db locked", meta={"package": GAME_PACKAGE})
    assert bot.rolling.snapshot()[-1]["kind"] == "game_restart"

    with HistoryStore(tmp_path / "history.db") as reopened:
        rows = reopened.recall_history(kind="attack_done")
        assert len(rows) == 1
        assert rows[0]["message"] == "Attack #1 done"
        assert rows[0]["meta"] == {"stars": 2}


def test_restart_game_records_event_and_works_for_fakebot(make_game, monkeypatch, tmp_path):
    cfg = Config()
    cfg.home = tmp_path
    stopped: list[str] = []
    bot, _, device = _make_bot(make_game, monkeypatch, cfg=cfg, front="com.android.chrome")
    device.stop_app = lambda pkg: stopped.append(pkg)
    bot.ensure_game_running = lambda: None
    try:
        bot.restart_game()
        assert stopped == ["com.android.chrome", GAME_PACKAGE]
        snap = bot.rolling.snapshot()
        assert len(snap) == 1
        assert snap[0]["kind"] == "game_restart"
        assert snap[0]["meta"] == {"package": GAME_PACKAGE, "intruder": "com.android.chrome"}
    finally:
        if bot.history is not None:
            bot.history.close()

    # Bare FakeBot without Bot.__init__ must still succeed via getattr guards.
    fake_stopped: list[str] = []
    fake = SimpleNamespace(
        game=SimpleNamespace(
            device=SimpleNamespace(
                foreground_package=lambda: "com.android.chrome",
                stop_app=lambda pkg: fake_stopped.append(pkg),
            ),
            wait=lambda _s: None,
        ),
        config=Config(),
        ensure_game_running=lambda: None,
    )
    botmodule.Bot.restart_game(fake)
    assert fake_stopped == ["com.android.chrome", GAME_PACKAGE]


def test_system2_disabled_never_calls_network(make_game, monkeypatch):
    def forbid_network(*_args, **_kwargs):
        raise AssertionError("network must never be called when System2 is disabled")

    monkeypatch.setattr(urllib.request, "urlopen", forbid_network)
    bot, _, _ = _make_bot(make_game, monkeypatch)
    bot.recover = lambda: None
    bot.system2.analyze = Mock(side_effect=forbid_network)

    assert bot._consult_system2("stuck_screen") is None
    bot._round_failed(RuntimeError("boom"))
    assert bot.errors == 1
    assert bot.rolling.snapshot()[-1]["kind"] == "cycle_error"
    assert bot.system2.analyze.call_count == 0


def test_system2_enabled_logs_advisory_and_never_crashes(make_game, monkeypatch, caplog):
    frame = np.full((32, 48, 3), 120, dtype=np.uint8)
    captured: list[tuple[str, dict]] = []

    def fake_transport(url, headers, payload, timeout):
        captured.append((url, payload))
        return {
            "choices": [
                {
                    "message": {
                        "content": '{"action":"dismiss","reason":"close ad","x":null,"y":null,"text":"","confidence":0.91}'
                    }
                }
            ]
        }

    bot, game, _ = _make_bot(make_game, monkeypatch, screen=frame)
    bot.recover = lambda: None
    bot.system2 = System2Advisor(
        System2Config(url="http://127.0.0.1:11434/v1", model="llava"),
        transport=fake_transport,
    )
    bot._record_event("game_restart", "prior restart", screen="home")

    with caplog.at_level(logging.INFO, logger=botmodule.__name__):
        bot._round_failed(GameNotInFront("com.android.chrome is in front"))

    assert len(captured) == 1
    user_text = captured[0][1]["messages"][1]["content"][0]["text"]
    assert "Trigger: chrome_intruder" in user_text
    assert "prior restart" in user_text
    assert "System2 advisory (chrome_intruder/system2): action=dismiss" in caplog.text

    # Non-foreground error uses stuck_screen trigger.
    bot._round_failed(RuntimeError("screen stuck"))
    assert len(captured) == 2
    assert "Trigger: stuck_screen" in captured[1][1]["messages"][1]["content"][0]["text"]

    # Encoding/advisor exception never crashes the round.
    bot.system2.analyze = Mock(side_effect=RuntimeError("advisor exploded"))
    assert bot._consult_system2("stuck_screen") is None

    # No screenshot -> skipped cleanly without calling analyze.
    bot.system2.analyze = Mock(side_effect=AssertionError("must not be called"))
    game.screen = None
    assert bot._consult_system2("stuck_screen") is None

    # Raw PNG bytes are accepted too.
    ok, buf = cv2.imencode(".png", frame)
    assert ok
    game.screen = buf.tobytes()
    bot.system2 = System2Advisor(
        System2Config(url="http://127.0.0.1:11434/v1", model="llava"),
        transport=fake_transport,
    )
    decision = bot._consult_system2("unknown_popup")
    assert decision is not None and decision.action == "dismiss"


def test_watcher_check_and_run_opt_in_lifecycle(make_game, monkeypatch, tmp_path):
    # No watcher -> no-op, and bare FakeBot works too.
    bot, _, _ = _make_bot(make_game, monkeypatch)
    bot._watcher_check()
    botmodule.Bot._watcher_check(SimpleNamespace())

    # Foreground interrupt -> GameNotInFront.
    w_fg = FrameWatcher(package=GAME_PACKAGE, get_foreground=lambda: "com.android.chrome")
    w_fg.poll_once()
    bot.watcher = w_fg
    with pytest.raises(GameNotInFront, match="com.android.chrome"):
        bot._watcher_check()

    # Classifier interrupt -> WatchInterrupted.
    w_pop = FrameWatcher(
        package=GAME_PACKAGE,
        get_frame=lambda: b"frame",
        classifier=lambda _f: (INTERRUPT_POPUP_OVERLAY, "unexpected popup"),
    )
    w_pop.poll_once()
    bot.watcher = w_pop
    with pytest.raises(WatchInterrupted, match="unexpected popup"):
        bot._watcher_check()

    # run() with COCFARM_FRAME_WATCHER unset does NOT start watcher and closes history.
    cfg1 = Config()
    cfg1.home = tmp_path / "run_no_watcher"
    cfg1.home.mkdir()
    bot1, _, _ = _make_bot(make_game, monkeypatch, cfg=cfg1)
    bot1._check_display = lambda: None
    bot1._log_device = lambda: None
    bot1.pause_reason = lambda: ""
    bot1.cycle = Mock(side_effect=Stopped())
    assert bot1.history is not None
    bot1.run()
    assert bot1.watcher is None
    assert bot1.history._closed is True

    # run() with COCFARM_FRAME_WATCHER=1 starts foreground-only watcher (poll=1.0) and stops it in finally.
    cfg2 = Config()
    cfg2.home = tmp_path / "run_with_watcher"
    cfg2.home.mkdir()
    bot2, _, _ = _make_bot(make_game, monkeypatch, cfg=cfg2)
    monkeypatch.setenv("COCFARM_FRAME_WATCHER", "1")
    bot2._check_display = lambda: None
    bot2._log_device = lambda: None
    bot2.pause_reason = lambda: ""
    seen_running: list[bool] = []

    def stop_cycle():
        assert bot2.watcher is not None
        assert bot2.watcher.poll_interval == 1.0
        assert bot2.watcher._get_frame is None
        seen_running.append(bot2.watcher.is_running)
        raise Stopped()

    bot2.cycle = stop_cycle
    assert bot2.history is not None
    bot2.run()
    assert seen_running == [True]
    assert bot2.watcher is not None and not bot2.watcher.is_running
    assert bot2.history._closed is True


def test_fakebot_helpers_without_init():
    fake = SimpleNamespace()
    botmodule.Bot._record_event(fake, "attack_done", "noop")
    assert botmodule.Bot._consult_system2(fake, "stuck_screen") is None
    botmodule.Bot._watcher_check(fake)
