"""Fast persistent Windows WinRT OCR bridge (zero third-party PyPI dependencies).

Maintains a small pool of long-lived hidden PowerShell WinRT ``OcrEngine``
workers reading PNG bytes from memory (``InMemoryRandomAccessStream``) so
repeated OCR calls avoid ~400ms process startup and assembly-loading overhead
and write zero temporary image files to disk.

Falls back cleanly (returning ``None``) on non-Windows platforms or when
WinRT OCR is unavailable so callers can delegate to ``ocr.ps1``/``ocr_lines.ps1``.
"""

from __future__ import annotations

import atexit
import base64
import logging
import os
import queue
import subprocess
import threading

import cv2
import numpy as np

from farmbot.geometry import Rect

log = logging.getLogger(__name__)

_MAX_WORKERS = 3
_STARTUP_TIMEOUT = 15.0
_DEFAULT_TIMEOUT = 15.0
_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)

_PS_WORKER = r"""
$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Foundation, ContentType = WindowsRuntime]
$null = [Windows.Storage.Streams.InMemoryRandomAccessStream, Windows.Storage.Streams, ContentType = WindowsRuntime]
$null = [Windows.Storage.Streams.DataWriter, Windows.Storage.Streams, ContentType = WindowsRuntime]
$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
function Await($operation, [Type]$type) {
    $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
    $task.Wait()
    $task.Result
}
$engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
if ($null -eq $engine) {
    Write-Output 'UNAVAILABLE'
    exit 1
}
Write-Output 'READY'
while ($null -ne ($line = [Console]::In.ReadLine())) {
    if ($line -eq 'QUIT') { break }
    if (-not $line) { continue }
    try {
        $bytes = [Convert]::FromBase64String($line)
        $stream = [Windows.Storage.Streams.InMemoryRandomAccessStream]::new()
        $writer = [Windows.Storage.Streams.DataWriter]::new($stream.GetOutputStreamAt(0))
        $writer.WriteBytes($bytes)
        $null = Await ($writer.StoreAsync()) ([uint32])
        $null = $writer.DetachStream()
        $writer.Dispose()
        $stream.Seek(0)
        $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
        $bitmap = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
        $result = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
        $bitmap.Dispose()
        $stream.Dispose()
        foreach ($l in $result.Lines) {
            $x0 = [double]::MaxValue; $y0 = [double]::MaxValue; $x1 = 0.0; $y1 = 0.0
            foreach ($w in $l.Words) {
                $r = $w.BoundingRect
                $x0 = [Math]::Min($x0, $r.X); $y0 = [Math]::Min($y0, $r.Y)
                $x1 = [Math]::Max($x1, $r.X + $r.Width); $y1 = [Math]::Max($y1, $r.Y + $r.Height)
            }
            if ($l.Words.Count -gt 0) {
                "{0}`t{1}`t{2}`t{3}`t{4}" -f [int]$x0, [int]$y0, [int]($x1 - $x0), [int]($y1 - $y0), $l.Text
            }
        }
        Write-Output 'END'
    } catch {
        Write-Output 'ERR'
    }
}
"""

_ENCODED_CMD = base64.b64encode(_PS_WORKER.encode("utf-16le")).decode("ascii")


class _Worker:
    """Single persistent PowerShell WinRT OCR process."""

    def __init__(self) -> None:
        self.proc = subprocess.Popen(
            [
                "powershell",
                "-NoProfile",
                "-NonInteractive",
                "-ExecutionPolicy",
                "Bypass",
                "-EncodedCommand",
                _ENCODED_CMD,
            ],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            text=True,
            encoding="utf-8",
            errors="replace",
            creationflags=_NO_WINDOW,
        )
        ready = self._readline(_STARTUP_TIMEOUT)
        if ready != "READY":
            self.close()
            raise RuntimeError(f"WinRT OCR worker failed to start ({ready!r})")

    def _readline(self, timeout: float) -> str | None:
        if self.proc.stdout is None:
            return None
        out: list[str] = []
        done = threading.Event()

        def reader() -> None:
            try:
                assert self.proc.stdout is not None
                out.append(self.proc.stdout.readline().rstrip("\r\n"))
            except Exception:
                pass
            finally:
                done.set()

        t = threading.Thread(target=reader, daemon=True)
        t.start()
        if not done.wait(timeout):
            return None
        return out[0] if out else None

    def recognize(self, png_bytes: bytes, timeout: float = _DEFAULT_TIMEOUT) -> list[tuple[int, int, int, int, str]] | None:
        if self.proc.poll() is not None or self.proc.stdin is None:
            return None
        payload = base64.b64encode(png_bytes).decode("ascii")
        try:
            self.proc.stdin.write(payload + "\n")
            self.proc.stdin.flush()
        except OSError:
            return None
        rows: list[tuple[int, int, int, int, str]] = []
        while True:
            line = self._readline(timeout)
            if line is None or line == "ERR":
                return None
            if line == "END":
                return rows
            parts = line.split("\t")
            if len(parts) < 5:
                continue
            try:
                x, y, w, h = (int(v) for v in parts[:4])
            except ValueError:
                continue
            text = "\t".join(parts[4:]).strip()
            if text:
                rows.append((x, y, w, h, text))

    def alive(self) -> bool:
        return self.proc.poll() is None

    def close(self) -> None:
        try:
            if self.proc.poll() is None and self.proc.stdin is not None:
                try:
                    self.proc.stdin.write("QUIT\n")
                    self.proc.stdin.flush()
                except OSError:
                    pass
                try:
                    self.proc.wait(timeout=1.5)
                except subprocess.TimeoutExpired:
                    self.proc.kill()
        except Exception:
            try:
                self.proc.kill()
            except Exception:
                pass


_pool: queue.LifoQueue[_Worker] = queue.LifoQueue(maxsize=_MAX_WORKERS)
_pool_lock = threading.Lock()
_active_workers: set[_Worker] = set()
_disabled = False


def available() -> bool:
    """True when WinRT OCR can run on this host."""
    return os.name == "nt" and not _disabled


def _acquire() -> _Worker | None:
    global _disabled
    if not available():
        return None
    while True:
        try:
            worker = _pool.get_nowait()
        except queue.Empty:
            break
        if worker.alive():
            return worker
        with _pool_lock:
            _active_workers.discard(worker)
        worker.close()
    try:
        worker = _Worker()
    except Exception as exc:
        log.debug("WinRT OCR worker unavailable: %s", exc)
        _disabled = True
        return None
    with _pool_lock:
        _active_workers.add(worker)
    return worker


def _release(worker: _Worker, healthy: bool) -> None:
    if healthy and worker.alive():
        try:
            _pool.put_nowait(worker)
            return
        except queue.Full:
            pass
    with _pool_lock:
        _active_workers.discard(worker)
    worker.close()


def _encode_png(image: np.ndarray) -> bytes | None:
    if image is None or getattr(image, "size", 0) == 0:
        return None
    ok, buf = cv2.imencode(".png", image)
    return buf.tobytes() if ok else None


def _run_raw(image: np.ndarray, timeout: float = _DEFAULT_TIMEOUT) -> list[tuple[int, int, int, int, str]] | None:
    png = _encode_png(image)
    if not png:
        return None
    for _ in range(2):
        worker = _acquire()
        if worker is None:
            return None
        rows = worker.recognize(png, timeout=timeout)
        _release(worker, healthy=rows is not None)
        if rows is not None:
            return rows
    return None


def recognize_lines(
    image: np.ndarray,
    zoom: float = 1.0,
    timeout: float = _DEFAULT_TIMEOUT,
) -> list[tuple[Rect, str]] | None:
    """Recognize text lines with bounding boxes in ``image`` coordinates."""
    if not available() or image is None or getattr(image, "size", 0) == 0:
        return None
    target = (
        image
        if zoom == 1.0
        else cv2.resize(image, None, fx=zoom, fy=zoom, interpolation=cv2.INTER_CUBIC)
    )
    rows = _run_raw(target, timeout=timeout)
    if rows is None:
        return None
    return [
        (Rect(round(x / zoom), round(y / zoom), round(w / zoom), round(h / zoom)), text)
        for x, y, w, h, text in rows
    ]


def recognize_text(image: np.ndarray, timeout: float = _DEFAULT_TIMEOUT) -> str | None:
    """Recognize full text in ``image`` (lines joined by newlines), or ``None`` if unavailable."""
    rows = _run_raw(image, timeout=timeout)
    if rows is None:
        return None
    return "\n".join(text for _, _, _, _, text in rows)


def recognize_lines_tsv(image: np.ndarray, timeout: float = _DEFAULT_TIMEOUT) -> str | None:
    """Recognize lines formatted like ``ocr.ps1 -Lines`` (``x y w h\\ttext``)."""
    rows = _run_raw(image, timeout=timeout)
    if rows is None:
        return None
    return "\n".join(f"{x} {y} {w} {h}\t{text}" for x, y, w, h, text in rows)


def close() -> None:
    """Shut down all persistent WinRT OCR workers."""
    while True:
        try:
            worker = _pool.get_nowait()
            worker.close()
        except queue.Empty:
            break
    with _pool_lock:
        for worker in list(_active_workers):
            worker.close()
        _active_workers.clear()


atexit.register(close)
