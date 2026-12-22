"""Waiting for the text server: ready, exited and stuck."""
from __future__ import annotations

import io
import json
import urllib.error
from types import SimpleNamespace

import pytest

from orchestrator.catalog import Catalog
from orchestrator.hosts import text
from orchestrator.hosts.base import HostError
from orchestrator.hosts.text import TextHost


@pytest.fixture
def starting(tmp_path, monkeypatch):
    """A host whose server loads; ``clock`` seconds pass per health poll."""
    host = TextHost(binary_dir=tmp_path)
    host._process = SimpleNamespace(pid=1, poll=lambda: None)
    now = [0.0]
    monkeypatch.setattr(text.time, "monotonic", lambda: now[0])
    monkeypatch.setattr(text.time, "sleep", lambda seconds: now.__setitem__(0, now[0] + 10))
    return host, now


def refuse(*args, **kwargs):
    raise urllib.error.URLError("loading")


def test_a_slow_load_is_waited_for(starting, monkeypatch):
    host, now = starting

    class Healthy:
        status = 200
        __enter__ = lambda self: self
        __exit__ = lambda self, *exc: None

    monkeypatch.setattr(text.urllib.request, "urlopen",
                        lambda *a, **k: Healthy() if now[0] >= 400 else refuse())
    host._wait_for_health()
    assert now[0] == 400


def test_a_stuck_or_exited_server_fails_the_load(starting, monkeypatch):
    host, now = starting
    monkeypatch.setattr(text.urllib.request, "urlopen", refuse)
    with pytest.raises(HostError, match="not ready within 600 s"):
        host._wait_for_health()
    assert now[0] == 600
    host._process = SimpleNamespace(pid=1, poll=lambda: 3, returncode=3)
    with pytest.raises(HostError, match="exited with code 3"):
        host._wait_for_health()


def test_the_expert_cache_is_resized_live(monkeypatch):
    placement = Catalog.default().get("qwen4-35b-a3b-ud-q4kxl").placement
    base = placement.gpu_base_vram_gib
    host = TextHost(base_url="http://fake", vram_budget_gib=base + 4, placement=placement)
    sent, engine = [], {"cache": 4096, "free": 6144}

    def answer(request, timeout):
        assert request.full_url == "http://fake/v1/vram"
        reserve = json.loads(request.data)["reserve_mib"]
        sent.append(reserve)
        change = min(4096 - engine["cache"], engine["free"] - reserve)
        engine["cache"] += change
        engine["free"] -= change
        return io.BytesIO(json.dumps({"expert_cache_mib": engine["cache"],
                                      "vram_free_mib": engine["free"]}).encode())

    monkeypatch.setattr(text.urllib.request, "urlopen", answer)
    monkeypatch.setattr(text.time, "sleep", lambda seconds: None)
    assert host.resize_vram(-1, free_gib=6) == pytest.approx(base + 3)
    assert host.vram_budget_gib == pytest.approx(base + 3)  # A restart keeps this size.
    assert sent == [7168]
    # The engine overlooks 2 GiB of another program (exp. 0124): asked in its own numbers.
    assert host.resize_vram(-1, free_gib=5) == pytest.approx(base + 2)
    assert engine["cache"] == 2048
    monkeypatch.setattr(text.urllib.request, "urlopen", refuse)
    with pytest.raises(HostError, match="did not resize"):
        host.resize_vram(-1, free_gib=5)
    assert host.vram_budget_gib == pytest.approx(base + 2)
