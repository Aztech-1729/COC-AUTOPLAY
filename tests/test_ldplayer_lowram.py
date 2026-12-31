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
                "com.android.devicelockcontroller",  # Android 14 protected package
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
    assert "Refusing to disable protected package com.android.devicelockcontroller" in caplog.text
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
    assert "com.android.devicelockcontroller" not in pkgs
    assert "com.android.vending" not in pkgs
    assert "app.lawnchair" not in pkgs


def test_config_exposes_lightweight_audio_and_fps_overlay_keys() -> None:
    assert ldplayer.CONFIG["basicSettings.reduceAudio"] is True
    assert ldplayer.CONFIG["basicSettings.minReduceAudio"] is True
    assert ldplayer.CONFIG["basicSettings.displayFps"] is False
    assert ldplayer.CONFIG["basicSettings.verticalSync"] is False
    assert ldplayer.CONFIG["basicSettings.heightFrameRate"] is False


def _full_healthy_config(player_name: str = "COCFARM-3", **overrides: object) -> dict[str, object]:
    cfg: dict[str, object] = {
        "advancedSettings.cpuCount": 2,
        "advancedSettings.memorySize": 2048,
        "advancedSettings.resolution": {"width": 860, "height": 672},
        "advancedSettings.resolutionDpi": 240,
        "basicSettings.adbDebug": 1,
        "basicSettings.fps": 30,
        "basicSettings.verticalSync": False,
        "basicSettings.heightFrameRate": False,
        "basicSettings.reduceAudio": True,
        "basicSettings.minReduceAudio": True,
        "basicSettings.displayFps": False,
        "propertySettings.phoneManufacturer": "OnePlus",
        "propertySettings.phoneModel": "NE2211",
        "propertySettings.phoneIMEI": "000000000000111",
        "propertySettings.phoneIMSI": "000000000000222",
        "propertySettings.phoneSimSerial": "000000000000333",
        "propertySettings.phoneAndroidId": "0123456789abcdef",
        "propertySettings.macAddress": "020000000001",
        "propertySettings.phoneNumber": "5550100",
        "statusSettings.playerName": player_name,
        "statusSettings.sharedApplications": "C:/Shared/Apps",
        "statusSettings.sharedPictures": "C:/Shared/Pics",
        "statusSettings.sharedMisc": "C:/Shared/Misc",
    }
    # Pad realistic non-identity LDPlayer hotkey/network entries to exceed 1500 B.
    for i in range(40):
        cfg[f"hotkeySettings.key{i:02d}"] = f"Ctrl+Shift+{i:02d}"
    cfg.update(overrides)
    return cfg


def _wiped_config(**overrides: object) -> dict[str, object]:
    cfg: dict[str, object] = {
        "advancedSettings.resolution": {"width": 1280, "height": 720},
        "advancedSettings.resolutionDpi": 240,
        "propertySettings.phoneManufacturer": "OPPO",
        "propertySettings.phoneModel": "PHY110",
        "statusSettings.playerName": "LDPlayer-2",
        "propertySettings.phoneIMEI": "999999999999111",
        "propertySettings.phoneAndroidId": "fedcba9876543210",
        "propertySettings.macAddress": "020000000099",
    }
    cfg.update(overrides)
    return cfg


def test_backup_and_restore_wiped_config_preserves_existing_identity_keys(
    tmp_path, caplog: pytest.LogCaptureFixture
) -> None:
    import json

    install = ldplayer.Install(tmp_path, 14)
    cfg_path = install.config_file(2)
    bak_path = install.backup_file(2)
    cfg_path.parent.mkdir(parents=True)

    healthy = _full_healthy_config()
    raw_healthy = json.dumps(healthy, indent=4).encode("utf-8")
    assert len(raw_healthy) >= ldplayer.HEALTHY_CONFIG_MIN_BYTES
    cfg_path.write_bytes(raw_healthy)

    assert ldplayer.backup_config(install, 2) is True
    assert bak_path == tmp_path / "vms" / "config" / "cocfarm_backups" / "leidian2.config.bak"
    assert bak_path.read_bytes() == raw_healthy
    assert list(bak_path.parent.glob("*.tmp")) == []
    # Identical healthy config does not rewrite backup unnecessarily.
    assert ldplayer.backup_config(install, 2) is False
    # Healthy config is never overwritten by _restore_if_wiped.
    assert ldplayer._restore_if_wiped(install, 2) is False

    # Simulate LDPlayer 14 wiping leidian2.config on exit.
    wiped = _wiped_config()
    raw_wiped = json.dumps(wiped, indent=2).encode("utf-8")
    assert len(raw_wiped) < 700
    cfg_path.write_bytes(raw_wiped)

    # Backup refuses to be overwritten by the wiped file.
    assert ldplayer.is_healthy_config(wiped, len(raw_wiped)) is False
    assert ldplayer.backup_config(install, 2) is False
    assert bak_path.read_bytes() == raw_healthy

    with caplog.at_level(logging.WARNING):
        assert ldplayer._restore_if_wiped(install, 2) is True

    restored = json.loads(cfg_path.read_text(encoding="utf-8"))
    assert list(cfg_path.parent.glob("*.tmp")) == []
    # Non-identity keys restored from healthy backup.
    assert restored["statusSettings.playerName"] == "COCFARM-3"
    assert restored["advancedSettings.resolution"] == {"width": 860, "height": 672}
    assert restored["advancedSettings.resolutionDpi"] == 240
    assert restored["basicSettings.adbDebug"] == 1
    assert restored["propertySettings.phoneManufacturer"] == "OnePlus"
    assert restored["propertySettings.phoneModel"] == "NE2211"
    assert restored["advancedSettings.cpuCount"] == 2
    assert restored["advancedSettings.memorySize"] == 2048
    assert restored["basicSettings.fps"] == 30
    assert restored["basicSettings.reduceAudio"] is True
    assert restored["statusSettings.sharedApplications"] == "C:/Shared/Apps"
    # Existing identity keys from current config preserved verbatim!
    assert restored["propertySettings.phoneIMEI"] == "999999999999111"
    assert restored["propertySettings.phoneAndroidId"] == "fedcba9876543210"
    assert restored["propertySettings.macAddress"] == "020000000099"
    # Missing identity keys fall back to the instance's own backup.
    assert restored["propertySettings.phoneIMSI"] == "000000000000222"
    assert restored["propertySettings.phoneSimSerial"] == "000000000000333"
    assert restored["propertySettings.phoneNumber"] == "5550100"
    # Never log device identity values.
    assert "999999999999111" not in caplog.text
    assert "fedcba9876543210" not in caplog.text
    assert "020000000099" not in caplog.text


def test_backup_accepts_compact_default_leidian0_and_blocks_shrunk_overwrite(tmp_path) -> None:
    import json

    install = ldplayer.Install(tmp_path, 14)
    cfg_path = install.config_file(0)
    cfg_path.parent.mkdir(parents=True)

    # Mirrors default leidian0 (~1.3 KB, no playerName, has resolution/adb/hw/model).
    compact = {
        "advancedSettings.cpuCount": 2,
        "advancedSettings.memorySize": 2048,
        "advancedSettings.resolution": {"width": 860, "height": 672},
        "advancedSettings.resolutionDpi": 240,
        "basicSettings.adbDebug": 1,
        "basicSettings.fps": 30,
        "propertySettings.phoneManufacturer": "OnePlus",
        "propertySettings.phoneModel": "NE2211",
    }
    raw_compact = json.dumps(compact, indent=4).encode("utf-8")
    cfg_path.write_bytes(raw_compact)
    assert ldplayer.is_healthy_config(compact, len(raw_compact)) is True
    assert ldplayer.backup_config(install, 0) is True

    # Invalid resolution must not be treated as healthy.
    bad_res = dict(compact, **{"advancedSettings.resolution": {"width": 0, "height": 672}})
    assert ldplayer.is_healthy_config(bad_res, 2000) is False

    # Full backup (>= 1500 B) must refuse overwrite by a drastically shrunk config.
    full_cfg = _full_healthy_config()
    install.config_file(1).write_text(json.dumps(full_cfg, indent=4), encoding="utf-8")
    assert ldplayer.backup_config(install, 1) is True
    bak_bytes = install.backup_file(1).read_bytes()

    shrunk = dict(compact, **{"propertySettings.phoneModel": "PHY110"})
    install.config_file(1).write_text(json.dumps(shrunk), encoding="utf-8")
    assert ldplayer.backup_config(install, 1) is False
    assert install.backup_file(1).read_bytes() == bak_bytes
    assert ldplayer._restore_if_wiped(install, 1) is True
    assert json.loads(install.config_file(1).read_text(encoding="utf-8"))["propertySettings.phoneModel"] == "NE2211"


def test_restore_handles_corrupt_json_and_leaves_healthy_diff_untouched(tmp_path) -> None:
    import json

    install = ldplayer.Install(tmp_path, 14)
    cfg_path = install.config_file(2)
    cfg_path.parent.mkdir(parents=True)

    healthy = _full_healthy_config()
    cfg_path.write_text(json.dumps(healthy, indent=4), encoding="utf-8")
    assert ldplayer.backup_config(install, 2) is True

    # Healthy user edit (fps changed 30 -> 45) must NEVER be overwritten by backup.
    edited = dict(healthy, **{"basicSettings.fps": 45})
    cfg_path.write_text(json.dumps(edited, indent=4), encoding="utf-8")
    assert ldplayer._restore_if_wiped(install, 2) is False
    assert json.loads(cfg_path.read_text(encoding="utf-8"))["basicSettings.fps"] == 45

    # Corrupt JSON triggers clean restore from backup.
    cfg_path.write_text("{corrupt json", encoding="utf-8")
    assert ldplayer._restore_if_wiped(install, 2) is True
    restored = json.loads(cfg_path.read_text(encoding="utf-8"))
    assert restored["statusSettings.playerName"] == "COCFARM-3"
    assert restored["propertySettings.phoneIMEI"] == "000000000000111"


def test_open_device_restores_wiped_stopped_config_before_setup_needed(
    tmp_path, monkeypatch: pytest.MonkeyPatch
) -> None:
    import json

    _clear_ld_env(monkeypatch)
    monkeypatch.setenv(ldplayer.ENV_MEMORY, "2048")
    monkeypatch.setenv(ldplayer.ENV_FPS, "30")

    install = ldplayer.Install(tmp_path, 14)
    cfg_path = install.config_file(2)
    cfg_path.parent.mkdir(parents=True)
    cfg_path.write_text(json.dumps(_full_healthy_config(), indent=4), encoding="utf-8")
    assert ldplayer.backup_config(install, 2) is True
    cfg_path.write_text(json.dumps(_wiped_config(), indent=2), encoding="utf-8")

    class FakeDevice:
        def __init__(self, serial: str, adb: str) -> None:
            self.serial, self.adb = serial, adb

        def connect(self) -> None:
            return None

        def shell(self, *args: str) -> str:
            return "1" if args[-1] == "sys.boot_completed" else ""

        def foreground_package(self) -> str:
            return "com.supercell.clashofclans"

    list_calls = 0
    calls: list[list[str]] = []

    def run(cmd: list[str]) -> str:
        nonlocal list_calls
        args = cmd[1:]
        calls.append(args)
        if args[0] == "list2":
            list_calls += 1
            if list_calls == 1:
                return "2,LDPlayer-2,0,0,0,-1,-1,1280,720,240\n"
            return "2,COCFARM-3,0,0,0,-1,-1,860,672,240\n"
        return ""

    cfg = DeviceConfig(ldplayer=str(tmp_path), ldplayer_index=2, launch_emulator=True)
    monkeypatch.setattr(ldplayer, "switch_off_ad_apps", lambda *a, **k: None)
    monkeypatch.setattr(ldplayer, "start_ad_watch", lambda *a, **k: None)
    monkeypatch.setattr(ldplayer, "_sink_emulator_after_launch", lambda *a, **k: None)
    monkeypatch.setattr(ldplayer, "sharing_farm", lambda *a, **k: None)
    monkeypatch.setattr(ldplayer, "clear_port", lambda *a, **k: False)

    ldplayer.open_device(cfg, run=run, sleep=lambda s: None, find=lambda: [install], make=FakeDevice)

    # Restored config satisfied setup_needed cleanly without running ldconsole modify!
    assert not any(c[0] == "modify" for c in calls)
    restored = json.loads(cfg_path.read_text(encoding="utf-8"))
    assert restored["statusSettings.playerName"] == "COCFARM-3"
    assert restored["propertySettings.phoneIMEI"] == "999999999999111"
    assert restored["advancedSettings.resolution"] == {"width": 860, "height": 672}
    assert restored["basicSettings.adbDebug"] == 1
