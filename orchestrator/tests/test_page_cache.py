"""Page-cache warming for an evicted model: GGUF ranges, policy and the reader thread."""
from __future__ import annotations

import struct
import threading
import time
from pathlib import Path
from types import SimpleNamespace

from orchestrator.catalog import FileRole
from orchestrator.orchestrator import ModelOrchestrator
from orchestrator.page_cache import (
    GIB, PageCacheWarmer, WarmRequest, evicted_model_request, file_ranges, gguf_ranges,
)


def test_facade_warms_the_loaded_file_first_then_parts_then_the_projector(tmp_path) -> None:
    model = SimpleNamespace(downloads=tuple(
        SimpleNamespace(role=role, path=name) for role, name in (
            (FileRole.MMPROJ, "mmproj.gguf"), (FileRole.PART, "m-00002.gguf"),
            (FileRole.MODEL, "m-00001.gguf"))))
    facade = SimpleNamespace(
        _warm_files=None, catalog=SimpleNamespace(get=lambda identifier: model),
        resolved=SimpleNamespace(selections={"agentic": SimpleNamespace(model_ids=("m",))}),
        store=SimpleNamespace(installed=lambda m: SimpleNamespace(path=tmp_path)))
    assert ModelOrchestrator._page_cache_files(facade) == (
        tmp_path / "m-00001.gguf", tmp_path / "m-00002.gguf", tmp_path / "mmproj.gguf")


def _string(value: str) -> bytes:
    data = value.encode()
    return struct.pack("<Q", len(data)) + data


def write_gguf(path: Path, tensors: list[tuple[str, int]], alignment: int = 32) -> int:
    """A GGUF v3 file with a few metadata kinds and ``(name, nbytes)`` tensors."""
    kv = (_string("general.alignment") + struct.pack("<II", 4, alignment)
          + _string("tokenizer.tokens") + struct.pack("<IIQ", 9, 8, 2)
          + _string("a") + _string("bc")
          + _string("general.name") + struct.pack("<I", 8) + _string("fixture")
          + _string("scores") + struct.pack("<IIQ", 9, 6, 3) + struct.pack("<fff", 1, 2, 3))
    table, offset = b"", 0
    for name, size in tensors:
        table += _string(name) + struct.pack("<I", 1) + struct.pack("<Q", size)
        table += struct.pack("<IQ", 24, offset)  # I8, offset
        offset += -(-size // alignment) * alignment
    header = b"GGUF" + struct.pack("<IQQ", 3, len(tensors), 4) + kv + table
    data_start = -(-len(header) // alignment) * alignment
    path.write_bytes(header.ljust(data_start, b"\0") + b"\1" * offset)
    return data_start


def test_gguf_ranges_skip_lazily_read_tensors(tmp_path: Path) -> None:
    path = tmp_path / "model.gguf"
    data = write_gguf(path, [("blk.0.ffn_up_exps.weight", 64), ("per_layer_token_embd.weight", 96),
                             ("output.weight", 40)])
    size = path.stat().st_size
    assert gguf_ranges(path) == [(0, size)]
    # The excluded tensor's bytes (data+64 .. data+160) are not read.
    assert gguf_ranges(path, ("per_layer_token_embd",)) == [(0, data + 64), (data + 160, size)]
    only = tmp_path / "split2.gguf"
    data = write_gguf(only, [("per_layer_token_embd.weight", 128)])
    assert gguf_ranges(only, ("per_layer_token_embd",)) == [(0, data)]  # header only


def test_non_gguf_and_broken_files_are_read_whole(tmp_path: Path) -> None:
    blob = tmp_path / "weights.bin"
    blob.write_bytes(b"x" * 100)
    assert file_ranges(blob) == [(0, 100)]
    broken = tmp_path / "broken.gguf"
    broken.write_bytes(b"GGUF" + struct.pack("<I", 3) + b"\1")
    assert gguf_ranges(broken) is None
    assert file_ranges(broken) == [(0, broken.stat().st_size)]
    assert file_ranges(tmp_path / "missing.gguf") == []


def status(loaded=(), loading=(), evictions=(), loads=0) -> dict:
    return {"loaded": list(loaded), "loading": list(loading), "active": {},
            "evictions": list(evictions), "loads": loads}


def test_warming_is_wanted_only_while_the_evicted_model_is_away_and_no_load_runs() -> None:
    files = (Path("model.gguf"),)
    common = dict(exclude=("per_layer_token_embd",), plan_ram_gib=11.7,
                  available_ram_gib=20.0, pending_ram_gib=8.5)

    def request(state: dict):
        return evicted_model_request(state, "agentic", lambda: files, **common)

    assert request(status(loaded=["agentic"])) is None          # resident: nothing lost
    assert request(status()) is None                             # never evicted (startup)
    assert request(status(evictions=["agentic"], loading=["image_to_3d"])) is None  # disk busy
    assert request(status(evictions=["agentic"], loading=["agentic"])) is None
    wanted = request(status(evictions=["tts", "agentic", "agentic"], loaded=["image_to_3d"],
                            loads=5))
    assert wanted == WarmRequest(token=(2, 5), files=files, exclude=("per_layer_token_embd",),
                                 ram_floor_gib=13.7, budget_bytes=int(9.5 * GIB))
    # A model loaded after the pass (the 3D worker after the image job) may have pushed
    # the warmed pages out: a new token, so the next idle disk window warms again.
    again = request(status(evictions=["agentic"], loaded=["image_to_3d"], loads=6))
    assert again is not None and again.token == (1, 6)


class Want:
    def __init__(self, request: WarmRequest | None) -> None:
        self.request = request
        self.calls = 0

    def __call__(self) -> WarmRequest | None:
        self.calls += 1
        return self.request


def run_pass(warmer: PageCacheWarmer, request: WarmRequest) -> dict:
    warmer._pass(request)
    return warmer.passes[-1]


def test_warmer_reads_everything_once_per_token(tmp_path: Path) -> None:
    first, second = tmp_path / "a.bin", tmp_path / "b.bin"
    first.write_bytes(b"a" * 3000)
    second.write_bytes(b"b" * 1000)
    request = WarmRequest(1, (first, second), budget_bytes=10_000)
    want = Want(request)
    warmer = PageCacheWarmer(want, available_ram_gib=lambda: 30.0, chunk_bytes=512,
                             check_bytes=1024, poll_seconds=0.01)
    warmer.start()
    try:
        deadline = time.monotonic() + 5
        while not warmer.passes and time.monotonic() < deadline:
            time.sleep(0.01)
        time.sleep(0.1)  # further polls must not read again: token 1 is done
        assert [p["outcome"] for p in warmer.passes] == ["done"]
        assert warmer.passes[0]["bytes"] == 4000
        want.request = WarmRequest(2, (first,), budget_bytes=10_000)  # evicted again
        warmer.wake()
        while len(warmer.passes) < 2 and time.monotonic() < deadline:
            time.sleep(0.01)
        assert [p["token"] for p in warmer.passes] == [1, 2]
    finally:
        warmer.stop()
    assert warmer.status()["active"] is None


def test_warmer_stops_at_the_ram_budget_and_when_no_longer_wanted(tmp_path: Path) -> None:
    blob = tmp_path / "model.bin"
    blob.write_bytes(b"x" * 8192)
    budget = PageCacheWarmer(Want(None), available_ram_gib=lambda: 30.0, chunk_bytes=1000)
    request = WarmRequest(1, (blob,), budget_bytes=2500)
    outcome = run_pass(budget, request)
    assert outcome["outcome"] == "budget" and outcome["bytes"] == 2500
    assert budget._done_token == 1
    want = Want(None)  # e.g. a visual model started loading: the disk is needed
    stopped = PageCacheWarmer(want, available_ram_gib=lambda: 30.0, chunk_bytes=1024,
                              check_bytes=2048)
    outcome = run_pass(stopped, WarmRequest(1, (blob,), budget_bytes=10**6))
    assert outcome["outcome"] == "stopped" and outcome["bytes"] == 2048
    assert stopped._done_token is None  # retried when wanted again


def test_warmer_respects_the_ram_floor(tmp_path: Path) -> None:
    blob = tmp_path / "model.bin"
    blob.write_bytes(b"x" * 8192)
    ram = [10.0]
    request = WarmRequest(1, (blob,), ram_floor_gib=13.7, budget_bytes=10**6)
    warmer = PageCacheWarmer(Want(request), available_ram_gib=lambda: ram[0],
                             chunk_bytes=1024, check_bytes=1024)
    warmer._pass(request)
    warmer._pass(request)
    assert [p["outcome"] for p in warmer.passes] == ["ram"]  # skipped, recorded once
    ram[0] = 20.0
    seen = threading.Event()

    def shrinking() -> float:  # another process allocates during the pass
        if seen.is_set():
            return 12.0
        seen.set()
        return 20.0

    warmer._ram = shrinking
    outcome = run_pass(warmer, request)
    assert outcome["outcome"] == "ram" and 0 < outcome["bytes"] < 8192
