"""Waiting for the text server: ready, exited and stuck."""
from __future__ import annotations

import urllib.error
from types import SimpleNamespace

import pytest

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
