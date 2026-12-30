"""Regression tests for upstream v1.16/v1.17 ports and event-chest dark guard."""

from __future__ import annotations

from datetime import datetime
from types import SimpleNamespace

import numpy as np
import pytest

from farmbot import accounts, device as devmod, text
from farmbot.bot import Bot
from farmbot.config import Config
from farmbot.history import AttackRecord
from farmbot.tasks import attack, search, village
from farmbot.tasks.search import Loot
from farmbot.vision import Match


def test_event_chest_zero_dark_guard_in_settle_attack(tmp_path):
    cfg = Config()
    cfg.bot.history = str(tmp_path / "attacks.csv")
    bot = Bot(SimpleNamespace(screen=None), cfg)
    bot._pending = AttackRecord(
        time=datetime(2026, 12, 30, 12, 40, 14),
        target=Loot(359_285, 246_865, 3_893),
        before=Loot(13_491_301, 507_073, 24_064),
        stars=3,
        damage=100,
        account="",
    )
    bot._settle_attack(Loot(13_929_386, 833_938, 0))
    assert bot.gained == Loot(438_085, 326_865, 0)
    rows = (tmp_path / "attacks.csv").read_text(encoding="utf-8").splitlines()
    assert len(rows) == 2
    assert ",438085,326865,0," in rows[1]


def test_settle_attack_keeps_zero_dark_when_before_dark_is_zero(tmp_path):
    cfg = Config()
    cfg.bot.history = str(tmp_path / "attacks.csv")
    bot = Bot(SimpleNamespace(screen=None), cfg)
    bot._pending = AttackRecord(
        time=datetime(2026, 12, 30, 12, 40, 14),
        target=Loot(1_000, 2_000, 0),
        before=Loot(5_000, 6_000, 0),
        account="",
    )
    bot._settle_attack(Loot(6_000, 8_000, 0))
    assert bot.gained == Loot(1_000, 2_000, 0)


def test_whiter_fallback_reads_snowy_loot_and_rejects_tiny_noise():
    assert text.TextStyle(max_saturation=30, min_value=215) == text.WHITER
    assert text.WHITER_LEAST == 100

    class FakeGame:
        def __init__(self, reply):
            self.reply = reply
            self.styles = []

        def region(self, r):
            return r

        def read_number(self, region, font, *style):
            self.styles.append(style[0] if style else None)
            if style and style[0] == text.WHITER:
                return self.reply
            return None

    cfg = Config()
    ok = FakeGame(4_250)
    assert search._loot_number(ok, cfg.regions, "loot_dark", check_yellow=False, allow_rapid=False) == 4_250
    assert text.WHITER in ok.styles

    tiny = FakeGame(50)
    assert search._loot_number(tiny, cfg.regions, "loot_dark", check_yellow=False, allow_rapid=False) is None


def test_back_to_rim_clamps_off_map_points_and_keeps_on_map_points():
    # Centre of an 860x672 screen is well inside the map diamond.
    assert attack.back_to_rim((430, 300), (860, 672)) is None
    # Right edge is past the rim (out > 0.93 + 0.08): clamped inward along the ray.
    clamped = attack.back_to_rim((859, 300), (860, 672))
    assert clamped is not None
    assert 740 < clamped[0] < 810
    assert 295 <= clamped[1] <= 305
    # Top-left corner is well outside the diamond.
    corner = attack.back_to_rim((0, 0), (860, 672))
    assert corner is not None
    assert corner[0] > 100 and corner[1] > 100


def test_clear_gravestones_skips_matches_surrounded_by_water(monkeypatch):
    # Blue lake HSV hue ~105 (BGR: (220, 140, 40)), green grass HSV hue ~55 (BGR: (60, 170, 80)).
    screen = np.zeros((300, 300, 3), dtype=np.uint8)
    screen[:, :150] = (220, 140, 40)  # water on left
    screen[:, 150:] = (60, 170, 80)   # grass on right
    assert village._on_water(screen, 60, 120)
    assert not village._on_water(screen, 220, 120)

    tapped = []
    water_match = Match("gravestone", 60, 120, 0.9, 20, 20)
    grass_match = Match("gravestone", 220, 120, 0.85, 20, 20)

    class FakeGame:
        def __init__(self):
            self.screen = screen
            self.found_once = False

        def has(self, name):
            return True

        def refresh(self):
            return self.screen

        def find_all(self, name, threshold=0.8):
            if not self.found_once:
                self.found_once = True
                return [water_match, grass_match]
            return []

        def tap_match(self, match):
            tapped.append((match.x, match.y))

        def wait(self, seconds):
            pass

    monkeypatch.setattr(village, "deselect", lambda g: None)
    assert village.clear_gravestones(FakeGame())
    assert tapped == [(220, 120)]


def test_wait_counts_during_wait_look_duration_against_budget():
    from farmbot.game import Game

    now = [0.0]
    pauses = []

    def fake_sleep(seconds):
        pauses.append(seconds)
        now[0] += seconds

    game = Game(SimpleNamespace(screen=None), vision=SimpleNamespace(scales={}), sleep=fake_sleep, clock=lambda: now[0])
    looks = []

    def slow_look():
        looks.append(now[0])
        now[0] += 0.6  # simulates a slow ADB screenshot/check inside battle wait

    game.during_wait = slow_look
    game.wait(2.0, exact=True)
    # Without the fix, 4 looks of 0.6s + 2.0s pauses = 4.4s; with the fix it finishes around ~2.2s.
    assert len(looks) == 2
    assert now[0] < 2.5


def test_nowhere_for_loot_rests_instead_of_attacking_when_full():
    cfg = Config()
    cfg.attack.end_when_full = True
    cfg.storage.gold = 18_000_000
    cfg.storage.elixir = 18_000_000
    cfg.storage.dark = 300_000
    bot = Bot(SimpleNamespace(screen=None), cfg)
    bot.locked = dict
    assert bot._nowhere_for_loot(Loot(18_000_000, 18_000_000, 300_000))
    assert not bot._nowhere_for_loot(Loot(18_000_000, 17_000_000, 300_000))
    cfg.attack.end_when_full = False
    assert not bot._nowhere_for_loot(Loot(18_000_000, 18_000_000, 300_000))

    cfg.attack.end_when_full = True
    bot._no_battle = lambda: None
    bot._switch_when_full = lambda: False
    notes = []
    bot.notifier = SimpleNamespace(send=lambda *a, **kw: notes.append(a[0]))
    assert bot._rest_nowhere_for_loot() is False
    assert bot.resting_full is True
    assert notes == ["Storage full"]


def test_patient_adb_reconnects_until_device_returns(monkeypatch):
    now = [0.0]
    sleeps = []
    monkeypatch.setattr(devmod, "_clock", lambda: now[0])
    monkeypatch.setattr(devmod.time, "sleep", lambda s: (sleeps.append(s), now.__setitem__(0, now[0] + s)))

    attempts = [0]

    def runner(cmd):
        if cmd[1] == "connect":
            return b"connected"
        attempts[0] += 1
        if attempts[0] <= 3:
            raise devmod.DeviceError("error: device '127.0.0.1:5557' not found")
        return b"alive"

    dev = devmod.AdbDevice("127.0.0.1:5557", runner=runner)
    dev.patient = True
    assert dev.shell("echo", "alive") == "alive"
    assert attempts[0] == 4
    assert dev._gone is False


def test_patient_adb_respects_stop_asked(monkeypatch):
    now = [0.0]
    monkeypatch.setattr(devmod, "_clock", lambda: now[0])
    monkeypatch.setattr(devmod.time, "sleep", lambda s: now.__setitem__(0, now[0] + s))
    restarted = []

    def runner(cmd):
        if cmd[1] == "connect":
            return b"connected"
        raise devmod.DeviceError("error: device '127.0.0.1:5557' not found")

    dev = devmod.AdbDevice("127.0.0.1:5557", runner=runner)
    dev.patient = True
    dev.stop_asked = lambda: True
    monkeypatch.setattr(dev, "_restart_adb_server", lambda: restarted.append(True))
    with pytest.raises(devmod.DeviceError):
        dev.shell("echo", "x")
    assert restarted == [True]
    assert dev._gone is True


def test_accounts_rest_keeps_letters_after_mid_name_emoji():
    mask = np.zeros((26, 220), dtype=np.uint8)
    # First word cols 5..40, rows 6..18
    mask[6:18, 5:40] = 255
    mask[8:16, 15:20] = 0  # letter gap so fill < 0.7
    # Emoji gap 20 px, second word cols 60..85, rows 6..18
    mask[6:18, 60:85] = 255
    mask[8:16, 70:75] = 0
    rest = accounts._rest(mask, 39, 6, 17)
    assert rest == (60, 84)
    # Far-away white scenery past EMOJI_GAP is ignored.
    scenery = np.zeros((26, 220), dtype=np.uint8)
    scenery[6:18, 120:145] = 255
    assert accounts._rest(scenery, 39, 6, 17) is None
