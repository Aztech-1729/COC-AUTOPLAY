"""Regression tests for upstream wave-2 ports: a53c9b62, 43a41e51, fea19a31, 23c659d3/02aabe50."""

from __future__ import annotations

import json
import socket
import sqlite3
from datetime import date, datetime, UTC
from pathlib import Path
from types import SimpleNamespace

import pytest

from farmbot import adb_server, device, identity, merge, rewards
from farmbot.accounts import Profiles
from farmbot.device import AdbDevice, DeviceError
from farmbot.tasks import darkrun, voucher

FROZEN = "adb timed out: adb -P {port} connect 127.0.0.1:5705"
CANT_BIND = (
    "adb failed (1): error: could not install *smartsocket* listener: cannot bind to 127.0.0.1:{port}: "
    "Only one usage of each socket address\n* failed to start daemon *\nerror: cannot connect to daemon"
)


# ------------------------------------------------------------------
# a53c9b62: frozen ADB server port failover
# ------------------------------------------------------------------


@pytest.fixture
def silent_server(monkeypatch):
    sock = socket.socket()
    sock.bind(("127.0.0.1", 0))
    sock.listen()
    port = sock.getsockname()[1]
    monkeypatch.setattr(adb_server, "PROBE_WAIT", 1.0)
    monkeypatch.setattr(device, "SERVER_PORT", port)
    monkeypatch.setattr(device, "_ports", {})
    monkeypatch.setattr(device, "_left", set())
    yield port
    sock.close()


@pytest.mark.parametrize("said", [FROZEN, CANT_BIND])
def test_frozen_adb_server_moves_to_new_port(silent_server, said):
    ran: list[list[str]] = []

    def runner(cmd: list[str]) -> bytes:
        ran.append(cmd)
        if cmd[2] == str(silent_server):
            raise DeviceError(said.format(port=silent_server))
        return b"connected to 127.0.0.1:5705"

    d = AdbDevice("127.0.0.1:5705", "adb", runner)
    with pytest.raises(DeviceError):
        d.connect()
    d.connect()
    moved = int(ran[-1][2])
    assert moved != silent_server
    assert d._port == moved
    assert AdbDevice("127.0.0.1:5705", "adb", runner)._port == moved


def test_shared_port_5037_never_left(silent_server):
    def runner(cmd: list[str]) -> bytes:
        raise DeviceError(FROZEN.format(port=5037))

    d = AdbDevice("127.0.0.1:5705", "adb", runner, server_port=0)
    with pytest.raises(DeviceError):
        d.connect()
    assert d._server == [] and d._port == 5037


def test_free_port_not_marked_frozen(monkeypatch):
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    port = s.getsockname()[1]
    s.close()
    monkeypatch.setattr(device, "SERVER_PORT", port)
    monkeypatch.setattr(device, "_ports", {})
    monkeypatch.setattr(device, "_left", set())
    monkeypatch.setattr(device, "frozen", lambda _p: True)

    def runner(cmd: list[str]) -> bytes:
        raise DeviceError(FROZEN.format(port=port))

    d = AdbDevice("127.0.0.1:5705", "adb", runner)
    with pytest.raises(DeviceError):
        d.connect()
    assert d._port == port


# ------------------------------------------------------------------
# 43a41e51: identity & reversible profile merge (fake #ABC12345 only)
# ------------------------------------------------------------------


def test_identity_tag_and_name_matching():
    assert identity.player_tag(" #abc12345 ") == ""  # A/B/C/1/3/4/5? Only CoC alphabet allowed
    assert identity.player_tag(" #2pp9pyl ") == "#2PP9PYL"
    assert identity.player_tag("not-a-tag") == ""
    assert identity.tag_read("G9QJ8LUYV2").startswith("~")
    assert identity.same_tag("~9QJ8LUYV2", "~90J8LVYV2")
    assert not identity.same_tag("#2PP9PYL", "#2PP9PYQ")
    assert identity.names_alike("Alpha 1", "Alpha 2") == identity.OTHER
    assert identity.names_alike("Clasher", "clasher") == identity.SAME
    assert identity.names_alike("Alpha.One", "alphaone") == identity.MARKS
    assert identity.keys_alike("alpha0ne", "alphaone")


def test_merge_profiles_and_undo_round_trip(tmp_path: Path):
    profiles = Profiles(tmp_path / "profiles")
    profiles.folder.mkdir(parents=True)
    profiles.path("Main").write_text("[bot]\nmax_attacks = 0\n", encoding="utf-8")
    profiles.path("Dup").write_text("[bot]\nmax_attacks = 5\n", encoding="utf-8")
    profiles.village_path("Dup").write_text('{"export":{}}', encoding="utf-8")

    db = tmp_path / "history.db"
    with sqlite3.connect(db) as conn:
        conn.execute("CREATE TABLE battles (account TEXT, stars INT)")
        conn.execute("INSERT INTO battles VALUES ('Dup', 3), ('Main', 2)")
        conn.commit()

    tags = {"Main": "#2PP9PYL", "Dup": "#2PP9PYL"}
    assert merge.groups_by_tag(tags) == [["Main", "Dup"]] or merge.groups_by_tag(tags) == [["Dup", "Main"]]

    with pytest.raises(ValueError):
        merge.merge_profiles(profiles, "Main", ["Dup"], {"Main": "#2PP9PYL", "Dup": "#8GG9PYL"})

    backup = merge.merge_profiles(profiles, "Main", ["Dup"], tags, histories=[db])
    assert not profiles.path("Dup").exists()
    assert profiles.village_path("Main").exists()
    with sqlite3.connect(db) as conn:
        accounts = [r[0] for r in conn.execute("SELECT account FROM battles ORDER BY rowid").fetchall()]
    assert accounts == ["Main", "Main"]

    restored = merge.undo(profiles, backup)
    assert restored == ["Dup"]
    assert profiles.path("Dup").exists()
    with sqlite3.connect(db) as conn:
        accounts = [r[0] for r in conn.execute("SELECT account FROM battles ORDER BY rowid").fetchall()]
    assert accounts == ["Dup", "Main"]


# ------------------------------------------------------------------
# fea19a31: reward links & voucher claimer (strict allowlist)
# ------------------------------------------------------------------


def test_rewards_safe_parse_and_items():
    good_uuid = "11111111-2222-3333-4444-555555555555"
    good_url = f"https://link.clashofclans.com/en/?action=voucher&code={good_uuid}"
    evil_url = f"https://evil.example/?action=voucher&code={good_uuid}"
    store_url = "https://store.supercell.com/clashofclans/product/free-gift/abc-123"

    assert rewards.safe(rewards.VOUCHER, good_url)
    assert not rewards.safe(rewards.VOUCHER, evil_url)
    assert rewards.safe(rewards.STORE, store_url)

    payload = json.dumps({
        "data": [
            {"kind": "voucher", "label": "Book of Heroes + 50 Glowy Ore", "url": good_url, "expires": "2027-01-10"},
            {"kind": "voucher", "label": "Bad", "url": evil_url},
            {"kind": "voucher", "label": "Old", "url": "https://link.clashofclans.com/?action=voucher&code=99999999-2222-3333-4444-555555555555", "expires": "2026-12-01"},
        ]
    }).encode("utf-8")
    parsed = rewards.parse(payload, today=date(2026, 12, 31))
    assert len(parsed) == 1
    assert rewards.items(parsed[0]) == ["book_of_heroes", "glowy_ore"]

    kept: dict[str, dict] = {}
    now = datetime(2026, 12, 31, 12, 0, tzinfo=UTC)
    assert rewards.due(kept, parsed[0], now)
    rewards.note(kept, parsed[0], rewards.CLAIMED, now)
    assert not rewards.due(kept, parsed[0], now)


def test_voucher_rejects_unsafe_url_and_claims_valid():
    bad = rewards.Reward(rewards.VOUCHER, "Bad", "https://evil.example/voucher")
    dummy_game = SimpleNamespace(device=SimpleNamespace(open_link=lambda *_a: None))
    with pytest.raises(ValueError):
        voucher.claim(dummy_game, bad, "com.supercell.clashofclans")

    opened: list[str] = []
    clicked: list[str] = []
    screens_seq = iter([voucher.VOUCHER_TITLE, voucher.VOUCHER_TITLE, voucher.VOUCHER_RECEIVED, voucher.VOUCHER_RECEIVED])
    current = {"name": None}

    class FakeGame:
        device = SimpleNamespace(open_link=lambda url, _pkg: opened.append(url))
        _t = 0.0

        def has(self, _name):
            return True

        def clock(self):
            return self._t

        def wait(self, dt):
            self._t += dt

        def refresh(self):
            current["name"] = next(screens_seq, None)

        def find(self, name):
            return object() if name == current["name"] else None

        def click(self, name):
            clicked.append(name)
            return True

    good = rewards.Reward(
        rewards.VOUCHER,
        "Gift",
        "https://link.clashofclans.com/?action=voucher&code=11111111-2222-3333-4444-555555555555",
    )
    fake = FakeGame()
    assert voucher.can_claim(fake)
    assert voucher.claim(fake, good, "com.supercell.clashofclans") == rewards.CLAIMED
    assert opened == [good.url]
    assert clicked == [voucher.VOUCHER_CLAIM, voucher.T.OKAY]


# ------------------------------------------------------------------
# 23c659d3 / 02aabe50: darkrun drill Lightning bursts & adaptive mode
# ------------------------------------------------------------------


def test_darkrun_fixed_and_adaptive_modes():
    assert darkrun.clamp_lightnings(None) == 3
    assert darkrun.clamp_lightnings(0) == 0
    assert darkrun.clamp_lightnings(9) == 4

    casts: list[tuple[int, int]] = []
    dark_vals = iter([5000, 3500, 2000])
    s_fixed = darkrun.zap_drills(
        drills=[(100, 100), (200, 200)],
        spells_available=5,
        cast_at=lambda p: casts.append(p),
        read_dark=lambda: next(dark_vals, 2000),
        count=3,
    )
    assert s_fixed.spells_cast == 5
    assert s_fixed.drills_targeted == 2
    assert s_fixed.dark_gained == 3000
    assert casts == [(100, 100)] * 3 + [(200, 200)] * 2

    # Adaptive mode: stops moving onto next drill after drop < 0.9x previous gain
    casts2: list[tuple[int, int]] = []
    dark_vals2 = iter([10000, 9000, 8000, 7400, 6400])  # gains: 1000, 1000, 600 (stops!), 1000
    s_auto = darkrun.zap_drills(
        drills=[(10, 10), (20, 20)],
        spells_available=4,
        cast_at=lambda p: casts2.append(p),
        read_dark=lambda: next(dark_vals2, 6400),
        count=0,
    )
    assert s_auto.spells_cast == 4
    assert casts2 == [(10, 10), (10, 10), (10, 10), (20, 20)]
    assert darkrun.is_suspect_drop(4000, 300)
    assert not darkrun.should_strike_again(1000, 150, 1)
