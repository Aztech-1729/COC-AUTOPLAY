"""Unit tests for farmbot.watcher (mocked, no emulator/ADB required)."""

from __future__ import annotations

import threading
import time
from dataclasses import FrozenInstanceError

import numpy as np
import pytest

from farmbot import watcher as watcher_mod
from farmbot.game import GameNotInFront
from farmbot.watcher import (
    INTERRUPT_BATTLE_ENDED,
    INTERRUPT_FOREGROUND,
    INTERRUPT_POPUP_OVERLAY,
    INTERRUPT_STREAM_LOST,
    PLAY_STORE,
    FrameWatcher,
    InterruptEvent,
    WatchInterrupted,
    closed_loop_verify,
    frame_change_ratio,
)

GAME_PKG = "com.supercell.clashofclans"
CHROME_PKG = "com.android.chrome"


def _solid(value: int, shape: tuple[int, ...] = (20, 20, 3)) -> np.ndarray:
    return np.full(shape, value, dtype=np.uint8)


class _FakeClock:
    def __init__(self, start: float = 0.0) -> None:
        self.now = start

    def __call__(self) -> float:
        return self.now

    def sleep(self, seconds: float) -> None:
        self.now += seconds


# -- InterruptEvent & frame_change_ratio -------------------------------------


def test_interrupt_event_is_frozen() -> None:
    ev = InterruptEvent(kind=INTERRUPT_POPUP_OVERLAY, reason="ad popup", package=GAME_PKG)
    with pytest.raises(FrozenInstanceError):
        ev.kind = "other"  # type: ignore[misc]


def test_frame_change_ratio_numpy_and_edge_cases() -> None:
    a = _solid(10)
    b = _solid(10)
    c = _solid(10)
    c[:5, :, :] = 200  # 25% of pixels changed

    assert frame_change_ratio(None, a) == 0.0
    assert frame_change_ratio(a, None) == 0.0
    assert frame_change_ratio(a, b) == 0.0
    assert frame_change_ratio(a, c) == pytest.approx(0.25)
    assert frame_change_ratio(a, _solid(10, shape=(10, 10, 3))) == 1.0
    assert frame_change_ratio(np.empty((0, 0), dtype=np.uint8), np.empty((0, 0), dtype=np.uint8)) == 0.0

    with pytest.raises(ValueError, match="threshold"):
        frame_change_ratio(a, b, threshold=-1)


def test_frame_change_ratio_without_cv2_or_numpy(monkeypatch: pytest.MonkeyPatch) -> None:
    a = _solid(0)
    b = _solid(0)
    b[:, :10, :] = 255  # 50% changed

    monkeypatch.setattr(watcher_mod, "cv2", None)
    assert frame_change_ratio(a, b) == pytest.approx(0.5)

    monkeypatch.setattr(watcher_mod, "np", None)
    assert frame_change_ratio(bytes([0, 0, 0, 0]), bytes([0, 100, 0, 100])) == pytest.approx(0.5)
    assert frame_change_ratio(bytes([0, 0]), bytes([0, 0, 0])) == 1.0
    assert frame_change_ratio([1, 2, 3], [1, 9, 3]) == pytest.approx(1 / 3)


def test_frame_change_ratio_detects_hue_swap_with_equal_luminance() -> None:
    a = np.zeros((10, 10, 3), dtype=np.uint8)
    b = np.zeros((10, 10, 3), dtype=np.uint8)
    a[:, :, 2] = 200  # pure red
    b[:, :, 1] = 200  # pure green
    assert frame_change_ratio(a, b) == 1.0


# -- FrameWatcher interrupt detection ----------------------------------------


def test_watcher_validation_errors() -> None:
    with pytest.raises(ValueError, match="poll_interval"):
        FrameWatcher(poll_interval=0.0)
    with pytest.raises(ValueError, match="max_frame_errors"):
        FrameWatcher(max_frame_errors=0)


def test_watcher_detects_chrome_intruder_and_raises_game_not_in_front() -> None:
    seen: list[InterruptEvent] = []
    frame_calls = 0

    def get_frame() -> np.ndarray:
        nonlocal frame_calls
        frame_calls += 1
        return _solid(0)

    watcher = FrameWatcher(
        package=GAME_PKG,
        get_frame=get_frame,
        get_foreground=lambda: CHROME_PKG,
        poll_interval=0.01,
    )
    watcher.subscribe(seen.append)

    ev = watcher.poll_once()
    assert ev is not None
    assert ev.kind == INTERRUPT_FOREGROUND
    assert ev.package == CHROME_PKG
    assert CHROME_PKG in ev.reason
    assert watcher.should_abort() is True
    assert watcher.interrupt_event.is_set() is True
    assert watcher.latest_interrupt() == ev
    assert frame_calls == 0  # skips blocking frame grab once foreground is lost
    assert seen == [ev]

    # Same active intruder does not spam duplicate callback notifications.
    assert watcher.poll_once() is None
    assert len(seen) == 1

    with pytest.raises(GameNotInFront, match=CHROME_PKG):
        watcher.raise_if_interrupted()

    cleared = watcher.clear_interrupt()
    assert cleared == ev
    assert watcher.should_abort() is False
    assert watcher.latest_interrupt() is None
    watcher.raise_if_interrupted()


def test_watcher_play_store_reason_mentions_google_play() -> None:
    watcher = FrameWatcher(
        package=GAME_PKG,
        get_foreground=lambda: PLAY_STORE,
    )
    ev = watcher.poll_once()
    assert ev is not None
    assert ev.kind == INTERRUPT_FOREGROUND
    assert "Google Play" in ev.reason


def test_watcher_ignores_empty_foreground_package() -> None:
    watcher = FrameWatcher(package=GAME_PKG, get_foreground=lambda: "")
    assert watcher.poll_once() is None
    assert watcher.should_abort() is False


def test_watcher_custom_classifier_popup_and_battle_ended() -> None:
    results = iter(
        [
            None,
            (INTERRUPT_POPUP_OVERLAY, "event offer modal visible"),
            InterruptEvent(kind=INTERRUPT_BATTLE_ENDED, reason="return home shown", package=GAME_PKG),
        ]
    )
    frame = _solid(42)
    watcher = FrameWatcher(
        package=GAME_PKG,
        get_foreground=lambda: GAME_PKG,
        get_frame=lambda: frame,
        classifier=lambda _f: next(results),
    )

    assert watcher.poll_once() is None
    assert watcher.should_abort() is False

    popup = watcher.poll_once()
    assert popup is not None
    assert popup.kind == INTERRUPT_POPUP_OVERLAY
    assert popup.frame is frame
    with pytest.raises(WatchInterrupted, match="event offer modal") as exc_info:
        watcher.raise_if_interrupted()
    assert exc_info.value.event == popup

    battle = watcher.poll_once()
    assert battle is not None
    assert battle.kind == INTERRUPT_BATTLE_ENDED
    assert watcher.latest_interrupt() == battle


def test_watcher_emits_stream_lost_after_consecutive_failures_and_resets() -> None:
    actions = iter([RuntimeError("boom"), None, _solid(1), RuntimeError("lost1"), RuntimeError("lost2")])

    def get_frame() -> np.ndarray | None:
        item = next(actions)
        if isinstance(item, Exception):
            raise item
        return item

    watcher = FrameWatcher(
        package=GAME_PKG,
        get_frame=get_frame,
        max_frame_errors=2,
    )

    assert watcher.poll_once() is None  # 1st error
    assert watcher.should_abort() is False
    ev1 = watcher.poll_once()  # 2nd consecutive (None)
    assert ev1 is not None
    assert ev1.kind == INTERRUPT_STREAM_LOST
    assert "2 consecutive failures" in ev1.reason

    watcher.clear_interrupt()
    assert watcher.poll_once() is None  # healthy frame resets error counter
    assert watcher.poll_once() is None  # 1st error after reset
    ev2 = watcher.poll_once()  # 2nd error after reset
    assert ev2 is not None
    assert ev2.kind == INTERRUPT_STREAM_LOST


def test_watcher_never_leaks_exceptions_from_hooks_or_subscribers() -> None:
    good_events: list[InterruptEvent] = []
    seen_calls = threading.Event()
    calls = 0

    def bad_fg() -> str:
        raise RuntimeError("dumpsys failed")

    def bad_classifier(_f: np.ndarray) -> tuple[str, str]:
        raise RuntimeError("classifier crashed")

    def bad_subscriber(_ev: InterruptEvent) -> None:
        raise RuntimeError("subscriber crashed")

    def good_subscriber(ev: InterruptEvent) -> None:
        good_events.append(ev)
        seen_calls.set()

    # First verify foreground + classifier errors do not stop the background thread.
    watcher1 = FrameWatcher(
        package=GAME_PKG,
        get_foreground=bad_fg,
        get_frame=lambda: _solid(7),
        classifier=bad_classifier,
        poll_interval=0.01,
    )
    with watcher1:
        time.sleep(0.05)
        assert watcher1.is_running
        assert watcher1.should_abort() is False
    assert watcher1.is_running is False

    # Next verify subscriber error doesn't block other subscribers or crash thread.
    def flaky_frame() -> np.ndarray:
        nonlocal calls
        calls += 1
        raise OSError("pipe closed")

    watcher2 = FrameWatcher(
        package=GAME_PKG,
        get_frame=flaky_frame,
        poll_interval=0.01,
        max_frame_errors=1,
    )
    watcher2.subscribe(bad_subscriber)
    unsub = watcher2.subscribe(good_subscriber)
    with watcher2:
        assert seen_calls.wait(timeout=1.0)
        assert watcher2.is_running
    unsub()
    assert len(good_events) == 1
    assert good_events[0].kind == INTERRUPT_STREAM_LOST
    assert calls >= 1


def test_watcher_context_manager_stops_cleanly_and_is_idempotent() -> None:
    watcher = FrameWatcher(
        package=GAME_PKG,
        get_foreground=lambda: GAME_PKG,
        poll_interval=0.5,
    )
    watcher.start()
    thread_before = watcher._thread
    watcher.start()  # idempotent
    assert watcher._thread is thread_before
    assert watcher.is_running is True

    started = time.monotonic()
    watcher.stop(timeout=1.0)
    elapsed = time.monotonic() - started
    assert elapsed < 0.4  # woken by _stop_event, did not sleep full 0.5s poll_interval
    assert watcher.is_running is False

    with watcher:
        assert watcher.is_running is True
    assert watcher.is_running is False


def test_watcher_clear_interrupt_prevents_stale_poll_overwrite() -> None:
    in_fg = threading.Event()
    release_fg = threading.Event()

    def slow_fg() -> str:
        in_fg.set()
        release_fg.wait(timeout=1.0)
        return CHROME_PKG

    watcher = FrameWatcher(package=GAME_PKG, get_foreground=slow_fg)
    t = threading.Thread(target=watcher.poll_once)
    t.start()
    assert in_fg.wait(timeout=1.0)
    watcher.clear_interrupt()
    release_fg.set()
    t.join(timeout=1.0)
    assert watcher.should_abort() is False
    assert watcher.latest_interrupt() is None


def test_watcher_unsubscribe_and_manual_interrupt_flag() -> None:
    events: list[InterruptEvent] = []
    watcher = FrameWatcher(package=GAME_PKG, get_foreground=lambda: CHROME_PKG)
    unsub = watcher.subscribe(events.append)
    unsub()
    unsub()  # no-op when already removed
    assert watcher.poll_once() is not None
    assert events == []

    watcher.clear_interrupt()
    watcher.interrupt_event.set()
    with pytest.raises(WatchInterrupted, match="interrupt event"):
        watcher.raise_if_interrupted()


def test_watcher_subscriber_can_call_watcher_methods_without_deadlock() -> None:
    watcher = FrameWatcher(package=GAME_PKG, get_foreground=lambda: CHROME_PKG)

    def callback(_ev: InterruptEvent) -> None:
        assert watcher.should_abort() is True
        assert watcher.latest_interrupt() is not None
        watcher.unsubscribe(callback)

    watcher.subscribe(callback)
    ev = watcher.poll_once()
    assert ev is not None
    assert ev.kind == INTERRUPT_FOREGROUND


# -- closed_loop_verify ------------------------------------------------------


def test_closed_loop_verify_validation_errors() -> None:
    with pytest.raises(ValueError, match="timeout"):
        closed_loop_verify(_solid(0), lambda: _solid(0), timeout=-1.0)
    with pytest.raises(ValueError, match="interval"):
        closed_loop_verify(_solid(0), lambda: _solid(0), interval=-0.1)
    with pytest.raises(ValueError, match="min_change_ratio"):
        closed_loop_verify(_solid(0), lambda: _solid(0), min_change_ratio=1.5)


def test_closed_loop_verify_succeeds_on_frame_change() -> None:
    clock = _FakeClock()
    before = _solid(0)
    after = _solid(0)
    after[:10, :, :] = 255  # 50% changed
    frames = iter([before, before, after])

    res = closed_loop_verify(
        before,
        lambda: next(frames),
        timeout=2.0,
        interval=0.25,
        min_change_ratio=0.05,
        clock=clock,
        sleep=clock.sleep,
    )
    assert res.verified is True
    assert res.change_ratio == pytest.approx(0.5)
    assert res.elapsed == pytest.approx(0.5)
    assert res.interrupt_reason is None
    assert res.frame is after


def test_closed_loop_verify_succeeds_on_predicate_with_small_change() -> None:
    clock = _FakeClock()
    before = _solid(0, shape=(100, 100, 3))
    after = before.copy()
    after[0:2, 0:2, :] = 255  # only 0.04% changed

    res = closed_loop_verify(
        before,
        lambda: after,
        predicate=lambda f: int(f[0, 0, 0]) == 255,
        timeout=1.0,
        interval=0.1,
        min_change_ratio=0.05,
        clock=clock,
        sleep=clock.sleep,
    )
    assert res.verified is True
    assert res.change_ratio == pytest.approx(0.0004)


def test_closed_loop_verify_times_out_when_screen_unchanged() -> None:
    clock = _FakeClock()
    same = _solid(12)

    res = closed_loop_verify(
        same,
        lambda: same,
        timeout=1.0,
        interval=0.25,
        min_change_ratio=0.05,
        clock=clock,
        sleep=clock.sleep,
    )
    assert res.verified is False
    assert res.change_ratio == 0.0
    assert res.elapsed == pytest.approx(1.0)
    assert res.interrupt_reason is None


def test_closed_loop_verify_aborts_immediately_when_watcher_interrupted() -> None:
    watcher = FrameWatcher(package=GAME_PKG, get_foreground=lambda: CHROME_PKG)
    watcher.poll_once()
    reads = 0

    def read_frame() -> np.ndarray:
        nonlocal reads
        reads += 1
        return _solid(255)

    res = closed_loop_verify(
        _solid(0),
        read_frame,
        timeout=5.0,
        interval=0.5,
        watcher=watcher,
    )
    assert res.verified is False
    assert reads == 0  # aborted before even polling a frame
    assert res.interrupt_kind == INTERRUPT_FOREGROUND
    assert res.interrupt_reason is not None
    assert CHROME_PKG in res.interrupt_reason


def test_closed_loop_verify_wakes_immediately_on_background_interrupt() -> None:
    front = GAME_PKG
    watcher = FrameWatcher(
        package=GAME_PKG,
        get_foreground=lambda: front,
        poll_interval=0.01,
    )
    with watcher:
        timer = threading.Timer(0.05, lambda: _set_front_and_wait())

        def _set_front_and_wait() -> None:
            nonlocal front
            front = CHROME_PKG

        started = time.monotonic()
        timer.start()
        try:
            res = closed_loop_verify(
                _solid(0),
                lambda: _solid(0),
                timeout=3.0,
                interval=1.0,
                watcher=watcher,
            )
        finally:
            timer.cancel()
        elapsed = time.monotonic() - started

    assert res.verified is False
    assert res.interrupt_kind == INTERRUPT_FOREGROUND
    assert elapsed < 0.5  # interrupted well before the 1.0s poll interval / 3.0s timeout


def test_closed_loop_verify_handles_read_frame_exception_until_timeout() -> None:
    clock = _FakeClock()

    def failing_read() -> np.ndarray:
        raise RuntimeError("adb read timeout")

    res = closed_loop_verify(
        _solid(0),
        failing_read,
        timeout=0.5,
        interval=0.25,
        clock=clock,
        sleep=clock.sleep,
    )
    assert res.verified is False
    assert res.elapsed == pytest.approx(0.5)
    assert res.frame is None
