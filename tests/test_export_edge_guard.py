"""Edge-clamping and GameNotInFront guards for Settings -> Data Export."""

from __future__ import annotations

import logging

import pytest

from farmbot.device import DeviceError, switch_off_ad_apps
from farmbot.game import GameNotInFront
from farmbot.tasks import export
from farmbot.vision import Match


class _Clipboard:
    def __init__(self, initial: str = "before") -> None:
        self.value = initial

    def available(self) -> bool:
        return True

    def text(self) -> str:
        return self.value

    def set_text(self, value: str) -> bool:
        self.value = value
        return True


class _BounceGame:
    """Simulates app.lawnchair taking focus during Settings -> Data Export swipe."""

    def __init__(self, size: tuple[int, int] = (1177, 920)) -> None:
        self.size = size
        self.state = "village"
        self.swipes: list[tuple[int, int, int, int, int]] = []
        self.closed_calls = 0

    def has(self, _name: str) -> bool:
        return True

    def clock(self) -> float:
        return 0.0

    def wait(self, _seconds: float, exact: bool = False) -> None:
        return None

    def refresh(self) -> None:
        return None

    def tap(self, _x: int, _y: int, jitter: int = 0) -> None:
        self.state = "profile"

    def find(self, name: str, threshold: float | None = None, region: object = None) -> Match | None:
        if name == export.T.SETTINGS_TAB and self.state == "profile":
            return Match("t", 640, 165, 0.95, 100, 30)
        if name == export.T.MORE_SETTINGS and self.state == "settings":
            return Match("t", 590, 733, 0.95, 100, 30)
        return None

    def wait_for(self, name: str, timeout: float, interval: float = 0.5, threshold: float | None = None) -> Match | None:
        return self.find(name)

    def tap_match(self, match: Match) -> None:
        if self.state == "profile":
            self.state = "settings"
        elif self.state == "settings":
            self.state = "more"

    def swipe(self, x1: int, y1: int, x2: int, y2: int, duration_ms: int = 500) -> None:
        self.swipes.append((x1, y1, x2, y2, duration_ms))
        raise GameNotInFront("app.lawnchair is in front instead of the game")

    def click(self, name: str) -> bool:
        if name == export.T.CLOSE:
            self.closed_calls += 1
        return False


def test_list_swipe_unchanged_at_reference_size_and_clamped_when_shorter() -> None:
    class _Sized:
        def __init__(self, size: tuple[int, int]) -> None:
            self.size = size

    assert export._list_swipe(_Sized((1177, 920))) == export.LIST_SWIPE
    # On a shorter normalized screen (e.g., high ui_scale), y1 stays clear of the bottom edge.
    x1, y1, x2, y2 = export._list_swipe(_Sized((860, 672)))
    assert x1 == x2 == 411
    assert y2 == 274
    assert y1 <= 672 - round(672 * 0.12)


def test_copy_village_skips_close_all_windows_on_game_not_in_front(tmp_path, monkeypatch) -> None:
    closed: list[object] = []
    monkeypatch.setattr(export, "close_all_windows", lambda g: closed.append(g))
    clip = _Clipboard("kept")
    game = _BounceGame()

    with pytest.raises(GameNotInFront, match="app.lawnchair"):
        export.copy_village(game, clip, lock=str(tmp_path / "lock"))

    assert game.swipes == [(*export.LIST_SWIPE, 600)]
    assert closed == []
    assert clip.value == "kept"
    assert not (tmp_path / "lock").exists()


def test_check_snow_and_read_player_tag_skip_close_on_game_not_in_front(monkeypatch) -> None:
    closed: list[object] = []
    monkeypatch.setattr(export, "close_all_windows", lambda g: closed.append(g))

    snow_game = _BounceGame()
    with pytest.raises(GameNotInFront, match="app.lawnchair"):
        export.check_snow(snow_game)
    assert closed == []

    tag_game = _BounceGame()
    monkeypatch.setattr(export.wordbuttons, "read", lambda _screen: (_ for _ in ()).throw(GameNotInFront("app.lawnchair")))
    with pytest.raises(GameNotInFront, match="app.lawnchair"):
        export.read_player_tag(tag_game)
    assert closed == []


def test_copy_village_restores_clipboard_and_preserves_original_error(tmp_path, monkeypatch) -> None:
    # 1) Normal return where close_all_windows raises -> clipboard is still restored.
    clip = _Clipboard("original")
    game = _BounceGame()

    def _dirty_copy(_game, cb, _now):
        cb.set_text("exported")
        return "exported"

    monkeypatch.setattr(export, "_copy", _dirty_copy)
    monkeypatch.setattr(export, "close_all_windows", lambda _g: (_ for _ in ()).throw(GameNotInFront("app.lawnchair")))
    with pytest.raises(GameNotInFront, match="app.lawnchair"):
        export.copy_village(game, clip, lock=str(tmp_path / "lock"))
    assert clip.value == "original"

    # 2) _copy raises DeviceError and close_all_windows raises GameNotInFront -> original error wins + clipboard restored.
    def _failing_copy(_game, cb, _now):
        cb.set_text("exported")
        raise DeviceError("adb dropped")

    monkeypatch.setattr(export, "_copy", _failing_copy)
    with pytest.raises(DeviceError, match="adb dropped"):
        export.copy_village(game, clip, lock=str(tmp_path / "lock"))
    assert clip.value == "original"


def test_protected_package_security_exception_logs_one_line(caplog: pytest.LogCaptureFixture) -> None:
    trace = (
        "Exception occurred while executing 'disable-user':\n"
        "java.lang.SecurityException: Cannot disable a protected package: com.android.devicelockcontroller\n"
        "\tat com.android.server.pm.PackageManagerService.setEnabledSetting(PackageManagerService.java:1)\n"
        "\tat android.os.Binder.execTransact(Binder.java:2)\n"
    )

    class _DevStdout:
        def shell(self, *args: str) -> str:
            if args[:3] == ("pm", "list", "packages"):
                return ""
            return trace

    class _DevError:
        def shell(self, *args: str) -> str:
            if args[:3] == ("pm", "list", "packages"):
                return ""
            raise DeviceError(trace)

    for dev in (_DevStdout(), _DevError()):
        caplog.clear()
        with caplog.at_level(logging.INFO):
            switch_off_ad_apps(dev, ("com.android.devicelockcontroller",), "LDPlayer 14")
        msgs = [r.getMessage() for r in caplog.records]
        assert len(msgs) == 1
        assert msgs[0] == (
            "Couldn't switch off LDPlayer 14's com.android.devicelockcontroller: "
            "SecurityException: Cannot disable a protected package: com.android.devicelockcontroller"
        )
        assert "\n" not in msgs[0]
        assert "Binder.execTransact" not in msgs[0]
        assert "PackageManagerService" not in msgs[0]
