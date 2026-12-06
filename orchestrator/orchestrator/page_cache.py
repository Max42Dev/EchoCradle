"""Pull an evicted model's weight files back into the OS page cache in the background.

Why (exp. 0116/0119, L4 VM): after a visual worker ran, its weights and working set
push the LLM's GGUF out of the standby list. The next llama.cpp load then streams the
file from a disk capped at ~0.13 GiB/s (96 s instead of 13-17 s warm, plus ~20 s of
expert paging on the first request). Reading in parallel with that load cannot beat
the disk cap, so warming runs while the disk is otherwise idle: once the visual
model is loaded (its job computing) and between jobs, while the LLM is evicted.

The warmer reads sequentially with large buffers at low I/O and thread priority on
one daemon thread (never the event loop), checks between chunks whether it is still
wanted (cancellable: another model starts loading, the LLM is back, RAM got short,
shutdown) and reads only what llama.cpp needs: tensors it reads lazily (``exclude``
patterns of the placement profile, e.g. ``per_layer_token_embd``) are skipped.

Never open with ``FILE_FLAG_SEQUENTIAL_SCAN`` (``O_SEQUENTIAL``): Windows puts such
pages on the standby list at priority 2, below every ordinary cached page (5), so
with no free memory each chunk repurposes the warmer's own earlier chunks and a
15 GiB pass keeps ~0.6 GiB (exp. 0119 ``src/standby_priority.py``). Plain reads with
the low I/O hint land at priority 5.
"""
from __future__ import annotations

import logging
import os
import re
import struct
import sys
import threading
import time
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path
from typing import Any, BinaryIO

from .resolution import _available_ram_gib

log = logging.getLogger(__name__)

GIB = 1024 ** 3
CHUNK_BYTES = 8 * 1024 ** 2
#: Re-check whether warming is still wanted after this many bytes.
CHECK_BYTES = 64 * 1024 ** 2
#: Free RAM always left alone (page cache must never push the game into paging).
HEADROOM_GIB = 2.0


@dataclass(frozen=True)
class WarmRequest:
    """One warming target: ``token`` identifies it (a completed token is not re-read)."""

    token: Any
    files: tuple[Path, ...]
    #: Regex patterns (``re.search``) of tensor names llama.cpp reads lazily.
    exclude: tuple[str, ...] = ()
    #: Skip or stop when available RAM falls below this (the model's planned RAM +
    #: headroom): its own load would push the warmed pages out again.
    ram_floor_gib: float = 0.0
    #: Read at most this much in one pass (RAM that may hold the cache).
    budget_bytes: int = 0


def evicted_model_request(status: dict[str, Any], role: str,
                          files: Callable[[], tuple[Path, ...]], *,
                          exclude: tuple[str, ...], plan_ram_gib: float,
                          available_ram_gib: float, pending_ram_gib: float,
                          headroom_gib: float = HEADROOM_GIB) -> WarmRequest | None:
    """Warm ``role``'s files while it is evicted and the disk is otherwise idle.

    ``status`` is ``RuntimeAdmission.status()``. Wanted only after ``role`` was
    evicted (its cache is what visual work pushed out), while it is not resident and
    no model is loading (a load streams from the same capped disk; warming beside it
    only competes). One pass per eviction and per completed model load since
    (``token``): a load (e.g. the 3D worker's weights after an image job) may have
    displaced what was warmed; re-reading pages still cached costs little. RAM:
    skipped below the model's planned RAM + headroom; at most what is available
    beyond headroom and the RAM that running jobs may still allocate.
    """
    if (role in status["loaded"] or status["loading"]
            or role not in status["evictions"]):
        return None
    budget = available_ram_gib - headroom_gib - pending_ram_gib
    return WarmRequest(token=(status["evictions"].count(role), status["loads"]), files=files(),
                       exclude=exclude, ram_floor_gib=plan_ram_gib + headroom_gib,
                       budget_bytes=max(0, int(budget * GIB)))


# -- GGUF tensor table -------------------------------------------------------------

_SCALARS = {0: "B", 1: "b", 2: "H", 3: "h", 4: "I", 5: "i", 6: "f", 7: "?", 10: "Q",
            11: "q", 12: "d"}


def _unpack(stream: BinaryIO, fmt: str) -> Any:
    size = struct.calcsize("<" + fmt)
    data = stream.read(size)
    if len(data) != size:
        raise ValueError("truncated GGUF header")
    return struct.unpack("<" + fmt, data)[0]


def _skip_value(stream: BinaryIO, kind: int) -> None:
    if kind in _SCALARS:
        stream.seek(struct.calcsize("<" + _SCALARS[kind]), 1)
    elif kind == 8:
        stream.seek(_unpack(stream, "Q"), 1)
    elif kind == 9:
        inner, count = _unpack(stream, "I"), _unpack(stream, "Q")
        if inner in _SCALARS:
            stream.seek(count * struct.calcsize("<" + _SCALARS[inner]), 1)
        else:
            for _ in range(count):
                _skip_value(stream, inner)
    else:
        raise ValueError(f"unknown GGUF value type {kind}")


def gguf_ranges(path: Path, exclude: tuple[str, ...] = ()) -> list[tuple[int, int]] | None:
    """Merged ``(start, end)`` byte ranges of the header and every tensor whose name
    matches no ``exclude`` pattern, in file order; ``None`` when not a GGUF v2/v3."""
    patterns = [re.compile(pattern) for pattern in exclude]
    try:
        size = path.stat().st_size
        with path.open("rb") as stream:
            if stream.read(4) != b"GGUF" or _unpack(stream, "I") not in (2, 3):
                return None
            tensors, entries = _unpack(stream, "Q"), _unpack(stream, "Q")
            alignment = 32
            for _ in range(entries):
                key = stream.read(_unpack(stream, "Q")).decode("utf-8", "replace")
                kind = _unpack(stream, "I")
                if key == "general.alignment" and kind == 4:
                    alignment = _unpack(stream, "I")
                else:
                    _skip_value(stream, kind)
            table: list[tuple[int, bool]] = []
            for _ in range(tensors):
                name = stream.read(_unpack(stream, "Q")).decode("utf-8", "replace")
                stream.seek(_unpack(stream, "I") * 8 + 4, 1)  # dims, ggml type
                offset = _unpack(stream, "Q")
                table.append((offset, any(p.search(name) for p in patterns)))
            data = -(-stream.tell() // alignment) * alignment
    except (OSError, ValueError, struct.error, MemoryError):
        return None
    table.sort()
    ranges: list[tuple[int, int]] = [(0, min(data, size))]
    for index, (offset, skipped) in enumerate(table):
        start = data + offset
        end = data + table[index + 1][0] if index + 1 < len(table) else size
        if skipped or start >= end or end > size:
            continue
        if ranges and ranges[-1][1] == start:
            ranges[-1] = (ranges[-1][0], end)
        else:
            ranges.append((start, end))
    return ranges


def file_ranges(path: Path, exclude: tuple[str, ...] = ()) -> list[tuple[int, int]]:
    """What warming reads of one file: GGUF tensor ranges, else the whole file."""
    ranges = gguf_ranges(path, exclude) if path.suffix.lower() == ".gguf" else None
    if ranges is None:
        try:
            ranges = [(0, path.stat().st_size)]
        except OSError:
            ranges = []
    return ranges


# -- low priority reads ------------------------------------------------------------

def _lower_priority(handle_fd: int | None = None) -> None:
    """Below-normal thread priority and a low I/O priority hint for one handle
    (Windows). Best effort: other platforms and failures read at normal priority."""
    if sys.platform != "win32":
        return
    try:
        import ctypes
        import msvcrt

        kernel32 = ctypes.windll.kernel32
        if handle_fd is None:
            kernel32.SetThreadPriority(kernel32.GetCurrentThread(), -1)  # BELOW_NORMAL
            return
        hint = ctypes.c_int(1)  # IO_PRIORITY_HINT IoPriorityLow
        kernel32.SetFileInformationByHandle(
            ctypes.c_void_p(msvcrt.get_osfhandle(handle_fd)), 12,  # FileIoPriorityHintInfo
            ctypes.byref(hint), ctypes.sizeof(hint))
    except Exception:  # noqa: BLE001 - priority is an optimisation only
        pass


class PageCacheWarmer:
    """One daemon thread; ``wake()`` (any thread, cheap) re-evaluates ``want``.

    ``want()`` returns the current ``WarmRequest`` or None; it is polled between
    chunks too, and a changed token or None stops the pass. A pass ends ``done``
    (all ranges read), ``budget`` (RAM allowance read; also done), ``stopped``
    (no longer wanted; retried when wanted again), ``ram`` (RAM below the floor)
    or ``failed``. ``passes`` keeps the last outcomes for diagnostics.
    """

    def __init__(self, want: Callable[[], WarmRequest | None], *,
                 available_ram_gib: Callable[[], float] = _available_ram_gib,
                 chunk_bytes: int = CHUNK_BYTES, check_bytes: int = CHECK_BYTES,
                 poll_seconds: float = 1.0) -> None:
        self._want = want
        self._ram = available_ram_gib
        self._chunk, self._check, self._poll = chunk_bytes, check_bytes, poll_seconds
        self._event = threading.Event()
        self._stopping = False
        self._thread: threading.Thread | None = None
        self._done_token: Any = None
        self._ranges: dict[tuple[Path, tuple[str, ...]], list[tuple[int, int]]] = {}
        self.passes: list[dict[str, Any]] = []
        self.active: dict[str, Any] | None = None

    def start(self) -> None:
        if self._thread is None:
            self._thread = threading.Thread(target=self._loop, name="page-cache-warmer",
                                            daemon=True)
            self._thread.start()

    def stop(self) -> None:
        self._stopping = True
        self._event.set()
        if self._thread is not None and self._thread is not threading.current_thread():
            self._thread.join(10)

    def wake(self) -> None:
        self._event.set()

    def status(self) -> dict[str, Any]:
        return {"active": dict(self.active) if self.active else None,
                "passes": list(self.passes)}

    def _loop(self) -> None:
        _lower_priority()
        while not self._stopping:
            self._event.wait(self._poll)
            self._event.clear()
            if self._stopping:
                return
            try:
                request = self._want()
                if request is not None and request.token != self._done_token:
                    self._pass(request)
            except Exception:  # noqa: BLE001 - warming is an optimisation only
                log.exception("Page cache warming failed")

    def _still_wanted(self, request: WarmRequest) -> str | None:
        if self._stopping:
            return "stopped"
        current = self._want()
        if current is None or current.token != request.token:
            return "stopped"
        if self._ram() < request.ram_floor_gib:
            return "ram"
        return None

    def _record(self, request: WarmRequest, outcome: str, read: int, began: float) -> None:
        seconds = time.monotonic() - began
        entry = {"token": request.token, "outcome": outcome, "bytes": read,
                 "gib": round(read / GIB, 3),
                 "seconds": round(seconds, 1),
                 "gib_per_s": round(read / GIB / seconds, 3) if seconds > 0 else None}
        self.passes = [*self.passes[-19:], entry]
        self.active = None
        log.info("Page cache warming %s: %.2f GiB in %.1f s", outcome, read / GIB, seconds)
        if outcome in ("done", "budget"):
            self._done_token = request.token

    def _pass(self, request: WarmRequest) -> None:
        began, read = time.monotonic(), 0
        if self._ram() < request.ram_floor_gib or request.budget_bytes <= 0:
            last = self.passes[-1] if self.passes else {}
            if (last.get("token"), last.get("outcome")) != (request.token, "ram"):
                self._record(request, "ram", 0, began)  # Recorded once, retried quietly.
            return
        self.active = {"token": request.token, "gib": 0.0}
        buffer = bytearray(self._chunk)
        view = memoryview(buffer)
        since_check = 0
        for path in request.files:
            key = (path, request.exclude)
            if key not in self._ranges:
                self._ranges[key] = file_ranges(path, request.exclude)
            for start, end in self._ranges[key]:
                try:
                    fd = os.open(path, os.O_RDONLY | getattr(os, "O_BINARY", 0))
                except OSError:
                    self._record(request, "failed", read, began)
                    return
                try:
                    _lower_priority(fd)
                    with os.fdopen(fd, "rb", buffering=0) as stream:
                        stream.seek(start)
                        position = start
                        while position < end:
                            wanted = min(self._chunk, end - position,
                                         request.budget_bytes - read)
                            got = stream.readinto(view[:wanted])
                            if not got:
                                break
                            position += got
                            read += got
                            since_check += got
                            self.active = {"token": request.token,
                                           "gib": round(read / GIB, 3)}
                            if read >= request.budget_bytes:
                                self._record(request, "budget", read, began)
                                return
                            if since_check >= self._check:
                                since_check = 0
                                reason = self._still_wanted(request)
                                if reason is not None:
                                    self._record(request, reason, read, began)
                                    return
                except OSError:
                    self._record(request, "failed", read, began)
                    return
        self._record(request, "done", read, began)
