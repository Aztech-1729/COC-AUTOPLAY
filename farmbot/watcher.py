"""Decoupled background frame/foreground perception and post-action verification.

Adapts MiniSkydive's perception-action decoupling pattern for Clash of Clans:
a lightweight daemon thread watches foreground package and frames without
blocking the action loop, raising an interrupt flag immediately when another
app steals focus, a battle ends, a popup appears, or the frame stream drops.
"""

from __future__ import annotations

import logging
import threading
import time
from collections.abc import Callable
from dataclasses import dataclass, field
from typing import Any

try:
    import numpy as np
except ImportError:  # pragma: no cover - optional dependency fallback
    np = None  # type: ignore[assignment]

try:
    import cv2
except ImportError:  # pragma: no cover - optional dependency fallback
    cv2 = None  # type: ignore[assignment]

log = logging.getLogger(__name__)

INTERRUPT_FOREGROUND = "foreground_lost"
INTERRUPT_BATTLE_ENDED = "battle_ended"
INTERRUPT_POPUP_OVERLAY = "popup_overlay"
INTERRUPT_STREAM_LOST = "stream_lost"
PLAY_STORE = "com.android.vending"

DEFAULT_POLL_INTERVAL = 0.25
DEFAULT_MAX_FRAME_ERRORS = 3
DEFAULT_CHANGE_THRESHOLD = 25

__all__ = [
    "INTERRUPT_BATTLE_ENDED",
    "INTERRUPT_FOREGROUND",
    "INTERRUPT_POPUP_OVERLAY",
    "INTERRUPT_STREAM_LOST",
    "PLAY_STORE",
    "FrameWatcher",
    "InterruptEvent",
    "VerifyResult",
    "WatchInterrupted",
    "closed_loop_verify",
    "frame_change_ratio",
]


@dataclass(frozen=True)
class InterruptEvent:
    """Immutable record of an asynchronous interruption observed by ``FrameWatcher``."""

    kind: str
    reason: str
    package: str = ""
    timestamp: float = field(default_factory=time.monotonic)
    frame: Any = None


@dataclass(frozen=True)
class VerifyResult:
    """Outcome of ``closed_loop_verify`` after sending an action."""

    verified: bool
    elapsed: float
    change_ratio: float
    interrupt_reason: str | None = None
    interrupt_kind: str | None = None
    frame: Any = None


class WatchInterrupted(RuntimeError):
    """Raised when ``FrameWatcher`` flags a non-foreground interruption."""

    def __init__(self, event: InterruptEvent):
        self.event = event
        super().__init__(event.reason)


InterruptCallback = Callable[[InterruptEvent], Any]
FrameClassifier = Callable[[Any], InterruptEvent | tuple[str, str] | None]


def frame_change_ratio(
    before: Any,
    after: Any,
    *,
    threshold: int | float = DEFAULT_CHANGE_THRESHOLD,
) -> float:
    """Return the fraction (0.0-1.0) of pixels/elements that changed meaningfully.

    Works on BGR/grayscale NumPy arrays (using OpenCV when available), byte
    buffers, or plain Python sequences. Returns ``0.0`` when either frame is
    ``None``, and ``1.0`` when frame shapes or lengths differ.
    """
    if threshold < 0:
        raise ValueError("threshold must be non-negative")
    if before is None or after is None:
        return 0.0
    if np is not None and isinstance(before, np.ndarray) and isinstance(after, np.ndarray):
        if before.shape != after.shape:
            return 1.0
        if before.size == 0:
            return 0.0
        if cv2 is not None and before.dtype == after.dtype and before.ndim in (2, 3):
            diff = cv2.absdiff(before, after)
        elif before.dtype.kind == "u" and after.dtype.kind == "u":
            diff = np.maximum(before, after) - np.minimum(before, after)
        else:
            diff = np.abs(before.astype(np.float32) - after.astype(np.float32))
        if diff.ndim == 3:
            return float(np.any(diff > threshold, axis=2).mean())
        return float((diff > threshold).mean())
    if isinstance(before, (bytes, bytearray, memoryview)) and isinstance(
        after, (bytes, bytearray, memoryview)
    ):
        if len(before) != len(after):
            return 1.0
        if not before:
            return 0.0
        changed = sum(abs(a - b) > threshold for a, b in zip(before, after))
        return changed / len(before)
    if isinstance(before, (list, tuple)) and isinstance(after, (list, tuple)):
        if len(before) != len(after):
            return 1.0
        if not before:
            return 0.0
        return sum(a != b for a, b in zip(before, after)) / len(before)
    return 0.0 if before == after else 1.0


def _foreground_reason(front: str, expected: str) -> str:
    if front == PLAY_STORE:
        return (
            f"Google Play ({PLAY_STORE}) is in front instead of {expected}; "
            "not continuing"
        )
    return f"{front} is in front instead of {expected} (it crashed or closed); not continuing"


def _normalize_classification(
    result: InterruptEvent | tuple[str, str] | None,
    *,
    package: str,
    timestamp: float,
    frame: Any,
) -> InterruptEvent | None:
    if result is None:
        return None
    if isinstance(result, InterruptEvent):
        return result
    if isinstance(result, tuple) and len(result) == 2:
        kind, reason = result
        return InterruptEvent(
            kind=str(kind),
            reason=str(reason),
            package=package,
            timestamp=timestamp,
            frame=frame,
        )
    log.debug("FrameWatcher ignored unexpected classifier result of type %s", type(result).__name__)
    return None


class FrameWatcher:
    """Background perception thread that monitors foreground app and frames.

    Never lets exceptions escape the watcher thread: foreground and classifier
    errors are logged and skipped, while repeated frame-read failures emit a
    ``stream_lost`` interrupt event.
    """

    def __init__(
        self,
        *,
        package: str = "",
        get_frame: Callable[[], Any] | None = None,
        get_foreground: Callable[[], str] | None = None,
        classifier: FrameClassifier | None = None,
        poll_interval: float = DEFAULT_POLL_INTERVAL,
        max_frame_errors: int = DEFAULT_MAX_FRAME_ERRORS,
        clock: Callable[[], float] = time.monotonic,
        name: str = "farmbot-watcher",
    ) -> None:
        if poll_interval <= 0:
            raise ValueError("poll_interval must be positive")
        if max_frame_errors < 1:
            raise ValueError("max_frame_errors must be at least 1")
        self.package = package
        self._get_frame = get_frame
        self._get_foreground = get_foreground
        self._classifier = classifier
        self.poll_interval = float(poll_interval)
        self.max_frame_errors = int(max_frame_errors)
        self._clock = clock
        self._name = name

        self.interrupt_event = threading.Event()
        self._stop_event = threading.Event()
        self._lock = threading.Lock()
        self._thread: threading.Thread | None = None
        self._latest: InterruptEvent | None = None
        self._subscribers: list[InterruptCallback] = []
        self._frame_errors = 0
        self._last_package = package
        self._generation = 0

    @property
    def is_running(self) -> bool:
        """Whether the background watcher thread is currently alive."""
        with self._lock:
            return self._thread is not None and self._thread.is_alive()

    def start(self) -> FrameWatcher:
        """Start the daemon watcher thread (idempotent if already running)."""
        with self._lock:
            if self._thread is not None and self._thread.is_alive():
                return self
            self._stop_event.clear()
            thread = threading.Thread(target=self._run, name=self._name, daemon=True)
            self._thread = thread
            thread.start()
        return self

    def stop(self, timeout: float = 2.0) -> None:
        """Signal the watcher thread to stop and wait up to ``timeout`` seconds."""
        self._stop_event.set()
        with self._lock:
            thread = self._thread
        if thread is not None and thread is not threading.current_thread():
            thread.join(timeout=timeout)
        with self._lock:
            if self._thread is thread and (thread is None or not thread.is_alive()):
                self._thread = None

    def __enter__(self) -> FrameWatcher:
        return self.start()

    def __exit__(self, exc_type: Any, exc: Any, tb: Any) -> None:
        self.stop()

    def subscribe(self, callback: InterruptCallback) -> Callable[[], None]:
        """Register ``callback`` for new interrupt events and return an unsubscribe fn."""
        with self._lock:
            if callback not in self._subscribers:
                self._subscribers.append(callback)

        def _remove() -> None:
            self.unsubscribe(callback)

        return _remove

    def unsubscribe(self, callback: InterruptCallback) -> None:
        """Remove a previously registered callback (no-op if absent)."""
        with self._lock:
            try:
                self._subscribers.remove(callback)
            except ValueError:
                pass

    def latest_interrupt(self) -> InterruptEvent | None:
        """Return the most recent unacknowledged interrupt event, if any."""
        with self._lock:
            return self._latest

    def clear_interrupt(self) -> InterruptEvent | None:
        """Clear the active interrupt flag and drop its retained frame reference."""
        with self._lock:
            previous = self._latest
            self._latest = None
            self._frame_errors = 0
            self._generation += 1
            self.interrupt_event.clear()
            return previous

    def should_abort(self) -> bool:
        """True when an interrupt has been signaled and not yet cleared."""
        return self.interrupt_event.is_set()

    def raise_if_interrupted(self) -> None:
        """Raise ``GameNotInFront`` or ``WatchInterrupted`` if interrupted."""
        event = self.latest_interrupt()
        if event is None:
            if self.interrupt_event.is_set():
                raise WatchInterrupted(
                    InterruptEvent(
                        kind="manual",
                        reason="watcher interrupt event was set",
                        package=self._last_package,
                        timestamp=self._clock(),
                    )
                )
            return
        if event.kind == INTERRUPT_FOREGROUND:
            from farmbot.game import GameNotInFront

            raise GameNotInFront(event.reason)
        raise WatchInterrupted(event)

    def poll_once(self) -> InterruptEvent | None:
        """Execute a single foreground + frame + classifier check safely."""
        with self._lock:
            gen = self._generation
        current_package = self._last_package

        if self._get_foreground is not None:
            try:
                front = self._get_foreground()
            except Exception as exc:
                log.debug("FrameWatcher foreground probe failed: %s", exc)
                front = ""
            if isinstance(front, str) and front:
                current_package = front
                with self._lock:
                    self._last_package = front
                if self.package and front != self.package:
                    event = InterruptEvent(
                        kind=INTERRUPT_FOREGROUND,
                        reason=_foreground_reason(front, self.package),
                        package=front,
                        timestamp=self._clock(),
                        frame=None,
                    )
                    if self._emit(event, expected_gen=gen):
                        return event
                    return None

        if self._get_frame is None:
            return None

        try:
            frame = self._get_frame()
        except Exception as exc:
            return self._handle_frame_failure(
                f"frame stream error: {type(exc).__name__}: {exc}",
                package=current_package,
                expected_gen=gen,
            )

        if frame is None:
            return self._handle_frame_failure(
                "frame stream returned None",
                package=current_package,
                expected_gen=gen,
            )

        with self._lock:
            if self._generation == gen:
                self._frame_errors = 0

        if self._classifier is None:
            return None

        try:
            raw_result = self._classifier(frame)
        except Exception as exc:
            log.debug("FrameWatcher classifier failed: %s", exc)
            return None

        event = _normalize_classification(
            raw_result,
            package=current_package,
            timestamp=self._clock(),
            frame=frame,
        )
        if event is None:
            return None
        if self._emit(event, expected_gen=gen):
            return event
        return None

    def _handle_frame_failure(
        self,
        reason: str,
        *,
        package: str,
        expected_gen: int,
    ) -> InterruptEvent | None:
        log.debug("FrameWatcher %s", reason)
        with self._lock:
            if self._generation != expected_gen:
                return None
            self._frame_errors += 1
            errors = self._frame_errors
        if errors < self.max_frame_errors:
            return None
        event = InterruptEvent(
            kind=INTERRUPT_STREAM_LOST,
            reason=f"{reason} ({errors} consecutive failures)",
            package=package,
            timestamp=self._clock(),
            frame=None,
        )
        if self._emit(event, expected_gen=expected_gen):
            return event
        return None

    def _emit(self, event: InterruptEvent, *, expected_gen: int) -> bool:
        with self._lock:
            if self._generation != expected_gen:
                return False
            latest = self._latest
            if (
                latest is not None
                and latest.kind == event.kind
                and latest.package == event.package
                and latest.reason == event.reason
            ):
                return False
            self._latest = event
            self.interrupt_event.set()
            callbacks = list(self._subscribers)
        for callback in callbacks:
            try:
                callback(event)
            except Exception as exc:
                log.warning("FrameWatcher subscriber failed: %s", exc)
        return True

    def _run(self) -> None:
        while not self._stop_event.is_set():
            try:
                self.poll_once()
            except Exception as exc:  # defensive belt-and-suspenders guard
                log.warning("FrameWatcher poll loop caught unexpected error: %s", exc)
            self._stop_event.wait(self.poll_interval)


def _watcher_interrupt(watcher: FrameWatcher | None) -> tuple[str, str] | None:
    if watcher is None or not watcher.should_abort():
        return None
    event = watcher.latest_interrupt()
    if event is None:
        return ("manual", "watcher interrupted")
    return (event.kind, event.reason)


def closed_loop_verify(
    before_frame: Any,
    read_frame: Callable[[], Any],
    predicate: Callable[[Any], bool] | None = None,
    *,
    timeout: float = 2.0,
    interval: float = 0.1,
    min_change_ratio: float = 0.01,
    clock: Callable[[], float] = time.monotonic,
    sleep: Callable[[float], None] = time.sleep,
    watcher: FrameWatcher | None = None,
) -> VerifyResult:
    """Poll frames after an action until verified, timed out, or interrupted.

    When ``predicate`` is provided, verification succeeds as soon as a non-``None``
    frame satisfies ``predicate(frame)``. Otherwise it succeeds when
    ``frame_change_ratio(before_frame, frame) >= min_change_ratio``.

    If ``watcher`` signals an interrupt before or during verification, this
    returns immediately with ``verified=False`` and the interrupt reason.
    """
    if timeout < 0:
        raise ValueError("timeout must be non-negative")
    if interval < 0:
        raise ValueError("interval must be non-negative")
    if not 0.0 <= min_change_ratio <= 1.0:
        raise ValueError("min_change_ratio must be between 0.0 and 1.0")

    start = clock()
    deadline = start + timeout
    last_ratio = 0.0
    last_frame: Any = None

    while True:
        interrupted = _watcher_interrupt(watcher)
        if interrupted is not None:
            kind, reason = interrupted
            return VerifyResult(
                verified=False,
                elapsed=max(0.0, clock() - start),
                change_ratio=last_ratio,
                interrupt_reason=reason,
                interrupt_kind=kind,
                frame=last_frame,
            )

        try:
            frame = read_frame()
        except Exception as exc:
            log.debug("closed_loop_verify frame read failed: %s", exc)
            frame = None

        interrupted = _watcher_interrupt(watcher)
        if interrupted is not None:
            kind, reason = interrupted
            return VerifyResult(
                verified=False,
                elapsed=max(0.0, clock() - start),
                change_ratio=last_ratio,
                interrupt_reason=reason,
                interrupt_kind=kind,
                frame=frame if frame is not None else last_frame,
            )

        if frame is not None:
            last_frame = frame
            last_ratio = frame_change_ratio(before_frame, frame)
            if predicate is not None:
                if predicate(frame):
                    return VerifyResult(
                        verified=True,
                        elapsed=max(0.0, clock() - start),
                        change_ratio=last_ratio,
                        frame=frame,
                    )
            elif last_ratio >= min_change_ratio:
                return VerifyResult(
                    verified=True,
                    elapsed=max(0.0, clock() - start),
                    change_ratio=last_ratio,
                    frame=frame,
                )

        now = clock()
        if now >= deadline:
            return VerifyResult(
                verified=False,
                elapsed=max(0.0, now - start),
                change_ratio=last_ratio,
                frame=last_frame,
            )

        step = min(interval, max(0.0, deadline - now))
        if watcher is not None and sleep is time.sleep:
            watcher.interrupt_event.wait(step)
        else:
            sleep(step)
