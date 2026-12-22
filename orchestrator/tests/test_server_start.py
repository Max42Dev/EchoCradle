"""Waiting for llama-server: a slow load goes on, a stuck one fails."""
from __future__ import annotations

import os
import urllib.error
from types import SimpleNamespace

import pytest

from orchestrator.hosts import text
from orchestrator.hosts.base import HostError
from orchestrator.hosts.text import TextHost


@pytest.fixture
def starting(tmp_path, monkeypatch):
    """A host whose server loads; ``clock`` seconds pass per health poll."""
    host = TextHost(binary_dir=tmp_path, startup_timeout_s=180.0)
    host._process = SimpleNamespace(pid=1, poll=lambda: None)
    now = [0.0]
    monkeypatch.setattr(text.time, "monotonic", lambda: now[0])
    monkeypatch.setattr(text.time, "sleep", lambda seconds: now.__setitem__(0, now[0] + 10))
    return host, now


def refuse(*args, **kwargs):
    raise urllib.error.URLError("loading")


def test_a_slow_load_that_still_reads_weights_is_not_given_up(starting, monkeypatch):
    host, now = starting
    monkeypatch.setattr(text, "_memory_counters", lambda pid: (int(now[0]), int(now[0])))

    class Healthy:
        status = 200
        __enter__ = lambda self: self
        __exit__ = lambda self, *exc: None

    monkeypatch.setattr(text.urllib.request, "urlopen",
                        lambda *a, **k: Healthy() if now[0] >= 600 else refuse())
    host._wait_for_health()
    assert now[0] == 600


@pytest.mark.parametrize("counters", [(5, 5), None])  # Stuck; or progress is unknown.
def test_a_load_without_progress_fails_after_the_timeout(starting, monkeypatch, counters):
    host, now = starting
    monkeypatch.setattr(text, "_memory_counters", lambda pid: counters)
    monkeypatch.setattr(text.urllib.request, "urlopen", refuse)
    with pytest.raises(HostError, match="no progress for 180"):
        host._wait_for_health()
    assert now[0] == 180


@pytest.mark.skipif(os.name != "nt", reason="Windows counters")
def test_counters_of_a_real_process():
    held, faults = text._memory_counters(os.getpid())
    assert held > 1 << 20 and faults > 0
    assert text._memory_counters(0x7FFFFFF0) is None
