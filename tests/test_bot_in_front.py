"""Foreground intruder cleanup in Bot.restart_game() and loading-screen safety in ensure_game_running()."""

import numpy as np
import pytest

from farmbot import bot as botmodule, screens
from farmbot.config import Config
from farmbot.device import DeviceError

from conftest import blank_screen, draw_button

GAME_PACKAGE = "com.supercell.clashofclans"


def _make_bot(make_game, front: str):
    game, device = make_game(lambda _d: np.zeros((10, 10, 3), dtype=np.uint8))
    game.package = GAME_PACKAGE
    stopped: list[str] = []
    started: list[str] = []
    device.foreground_package = lambda: front
    device.stop_app = lambda pkg: stopped.append(pkg)
    bot = botmodule.Bot(game, Config())
    bot.ensure_game_running = lambda: started.append("ready")
    return bot, device, stopped, started


@pytest.mark.parametrize("intruder", [
    "com.android.chrome",
    "com.android.vending",
    "com.android.browser",
    "org.mozilla.firefox",
])
def test_restart_game_force_stops_foreground_intruder(make_game, intruder):
    bot, _device, stopped, started = _make_bot(make_game, intruder)
    bot.restart_game()
    assert stopped == [intruder, GAME_PACKAGE]
    assert started == ["ready"]


@pytest.mark.parametrize("protected", [
    "",
    GAME_PACKAGE,
    "android",
    "com.android.systemui",
    "com.android.settings",
    "com.android.launcher",
    "com.android.launcher3",
    "com.google.android.apps.nexuslauncher",
    "app.lawnchair",
    "com.ldmnq.launcher3",
    "com.ldmnq.keyboard",
    "com.bluestacks.home",
    "com.bignox.app.store.hd",
])
def test_restart_game_does_not_stop_system_launcher_or_game_twice(make_game, protected):
    bot, _device, stopped, started = _make_bot(make_game, protected)
    bot.restart_game()
    assert stopped == [GAME_PACKAGE]
    assert started == ["ready"]


def test_restart_game_continues_if_foreground_check_raises(make_game):
    bot, device, stopped, started = _make_bot(make_game, "com.android.chrome")

    def boom():
        raise DeviceError("adb offline")

    device.foreground_package = boom
    bot.restart_game()
    assert stopped == [GAME_PACKAGE]
    assert started == ["ready"]


def test_ensure_game_running_does_not_tap_tutorial_overlay_while_loading(make_game, monkeypatch):
    def screen_fn(device):
        screen = blank_screen()
        if device.started and game.clock() >= 30:
            draw_button(screen, "buttons/battle", 200, 400)
        return screen

    game, device = make_game(screen_fn)
    device.package = "com.android.launcher"
    tapped = []
    monkeypatch.setattr(screens, "_tap_tutorial_overlay", lambda *_a, **_k: tapped.append(1) or True)

    bot = botmodule.Bot(game, Config())
    bot.ensure_game_running()
    assert tapped == []
    assert device.started == [GAME_PACKAGE]
