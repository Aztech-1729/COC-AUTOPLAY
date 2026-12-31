"""Configurable low-RAM / lightweight LDPlayer resource overrides."""

from __future__ import annotations

import logging

import pytest

from farmbot import ldplayer, standard
from farmbot.config import DeviceConfig


def _clear_ld_env(monkeypatch: pytest.MonkeyPatch) -> None:
    for var in (
        ldplayer.ENV_MEMORY,
        ldplayer.ENV_FPS,
        ldplayer.ENV_CPUS,
        ldplayer.ENV_DISABLE_PACKAGES,
        ldplayer.ENV_DISABLE_BLOAT,
    ):
        monkeypatch.delenv(var, raising=False)


def _baseline_settings(**overrides: object) -> dict[str, object]:
    base: dict[str, object] = {
        "advancedSettings.cpuCount": 2,
        "advancedSettings.memorySize": 4096,
        "basicSettings.fps": 60,
        "basicSettings.verticalSync": False,
        "basicSettings.heightFrameRate": False,
        "basicSettings.reduceAudio": True,
        "basicSettings.minReduceAudio": True,
        "basicSettings.displayFps": False,
        "basicSettings.adbDebug": 1,
        "propertySettings.phoneManufacturer": standard.MANUFACTURER,
        "propertySettings.phoneModel": standard.MODEL,
    }
    base.update(overrides)
    return base


def test_standard_defaults_and_resolution_remain_backwards_compatible(monkeypatch: pytest.MonkeyPatch) -> None:
    _clear_ld_env(monkeypatch)
    assert (standard.WIDTH, standard.HEIGHT, standard.DPI) == (860, 672, 240)
    assert standard.MEMORY == 4096
    assert standard.FPS == 60
    assert standard.CPUS == 2
    assert ldplayer.desired_memory() == 4096
    assert ldplayer.desired_fps() == 60
    assert ldplayer.desired_cpus() == 2
    assert ldplayer.AD_PACKAGES == ("com.android.ld.appstore",)
    assert ldplayer.disable_packages() == ("com.android.ld.appstore",)

    inst = ldplayer.Instance(0, "LDPlayer", False, 860, 672, 240)
    assert ldplayer.setup_needed(inst, _baseline_settings(), DeviceConfig()) == {}


def test_lowram_env_overrides_apply_without_touching_resolution(monkeypatch: pytest.MonkeyPatch) -> None:
    _clear_ld_env(monkeypatch)
    monkeypatch.setenv(ldplayer.ENV_MEMORY, "2048")
    monkeypatch.setenv(ldplayer.ENV_FPS, "25")
    monkeypatch.setenv(ldplayer.ENV_CPUS, "1")

    wrong_res = ldplayer.Instance(1, "COCFARM-2", False, 1280, 720, 160)
    settings = _baseline_settings(
        **{
            "advancedSettings.memorySize": 4096,
            "advancedSettings.cpuCount": 2,
            "basicSettings.fps": 60,
            "basicSettings.reduceAudio": False,
            "basicSettings.minReduceAudio": False,
            "basicSettings.displayFps": True,
        }
    )
    changes = ldplayer.setup_needed(wrong_res, settings, DeviceConfig())
    assert changes == {
        "--resolution": "860,672,240",
        "--cpu": 1,
        "--memory": 2048,
        "basicSettings.fps": 25,
        "basicSettings.reduceAudio": True,
        "basicSettings.minReduceAudio": True,
        "basicSettings.displayFps": False,
    }

    already_tuned = ldplayer.Instance(1, "COCFARM-2", False, 860, 672, 240)
    monkeypatch.setenv(ldplayer.ENV_FPS, "30")
    monkeypatch.setenv(ldplayer.ENV_CPUS, "2")
    tuned_settings = _baseline_settings(
        **{
            "advancedSettings.memorySize": 2048,
            "advancedSettings.cpuCount": 2,
            "basicSettings.fps": 30,
        }
    )
    assert ldplayer.setup_needed(already_tuned, tuned_settings, DeviceConfig()) == {}


@pytest.mark.parametrize(
    ("raw", "expected"),
    [
        ("2048", 2048),
        (" 4096 ", 4096),
        ("8192", 8192),
        ("1024", 2048),
        ("3072", 4096),
        ("16384", 8192),
        ("0", 4096),
        ("-2048", 4096),
        ("lots", 4096),
        ("", 4096),
    ],
)
def test_memory_env_clamp_and_fallback(
    monkeypatch: pytest.MonkeyPatch, raw: str, expected: int
) -> None:
    _clear_ld_env(monkeypatch)
    monkeypatch.setenv(ldplayer.ENV_MEMORY, raw)
    assert ldplayer.desired_memory() == expected


@pytest.mark.parametrize(
    ("raw", "expected"),
    [
        ("15", 15),
        ("25", 25),
        ("30", 30),
        ("60", 60),
        ("5", 15),
        ("120", 60),
        ("0", 60),
        ("-10", 60),
        ("fast", 60),
        ("", 60),
    ],
)
def test_fps_env_clamp_and_fallback(
    monkeypatch: pytest.MonkeyPatch, raw: str, expected: int
) -> None:
    _clear_ld_env(monkeypatch)
    monkeypatch.setenv(ldplayer.ENV_FPS, raw)
    assert ldplayer.desired_fps() == expected


@pytest.mark.parametrize(
    ("raw", "expected"),
    [
        ("1", 1),
        ("2", 2),
        ("4", 4),
        ("8", 4),
        ("0", 2),
        ("-2", 2),
        ("quad", 2),
        ("", 2),
    ],
)
def test_cpus_env_clamp_and_fallback(
    monkeypatch: pytest.MonkeyPatch, raw: str, expected: int
) -> None:
    _clear_ld_env(monkeypatch)
    monkeypatch.setenv(ldplayer.ENV_CPUS, raw)
    assert ldplayer.desired_cpus() == expected


def test_disable_packages_opt_in_blocks_core_and_invalid(
    monkeypatch: pytest.MonkeyPatch, caplog: pytest.LogCaptureFixture
) -> None:
    _clear_ld_env(monkeypatch)
    monkeypatch.setenv(
        ldplayer.ENV_DISABLE_PACKAGES,
        ",".join(
            [
                "com.google.ar.core",
                "com.android.ld.appstore",
                "com.android.chrome",  # sole WebView provider on LDPlayer 14
                "app.lawnchair",  # active launcher on LDPlayer 14
                "com.google.android.gms",
                "com.google.android.gsf",
                "com.android.vending",
                "com.android.providers.settings",
                "com.supercell.clashofclans",
                "com.ldmnq.launcher3",
                "com.android.inputmethod.pinyin",
                "com.android.settings",
                "com.android.systemui",
                "android",
                "not;valid",
                "com.google.ar.core",
            ]
        ),
    )
    with caplog.at_level(logging.WARNING):
        pkgs = ldplayer.disable_packages()
    assert pkgs == ("com.android.ld.appstore", "com.google.ar.core")
    assert "Refusing to disable protected package com.android.chrome" in caplog.text
    assert "Refusing to disable protected package app.lawnchair" in caplog.text
    assert "Refusing to disable protected package com.google.android.gms" in caplog.text
    assert "Refusing to disable protected package com.supercell.clashofclans" in caplog.text
    assert "Ignoring invalid package name" in caplog.text


def test_disable_bloat_flag_includes_verified_safe_packages(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    _clear_ld_env(monkeypatch)
    monkeypatch.setenv(ldplayer.ENV_DISABLE_BLOAT, "1")
    pkgs = ldplayer.disable_packages()
    assert pkgs[0] == "com.android.ld.appstore"
    assert "com.google.android.syncadapters.calendar" in pkgs
    assert "com.android.providers.calendar" in pkgs
    assert "com.android.chrome" not in pkgs
    assert "com.android.vending" not in pkgs
    assert "app.lawnchair" not in pkgs


def test_config_exposes_lightweight_audio_and_fps_overlay_keys() -> None:
    assert ldplayer.CONFIG["basicSettings.reduceAudio"] is True
    assert ldplayer.CONFIG["basicSettings.minReduceAudio"] is True
    assert ldplayer.CONFIG["basicSettings.displayFps"] is False
    assert ldplayer.CONFIG["basicSettings.verticalSync"] is False
    assert ldplayer.CONFIG["basicSettings.heightFrameRate"] is False
