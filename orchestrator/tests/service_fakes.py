"""Offline implementation of the new startup snapshot contract for boundary tests."""

from concurrent.futures import Future
from contextlib import contextmanager, nullcontext
from types import SimpleNamespace

from orchestrator.config import OrchestratorConfig


class FakeTicket:
    """Admission ticket stand-in: records its release, like admission.Ticket."""

    def __init__(self, role: str) -> None:
        self.role = role
        self.evicted: tuple[str, ...] = ()
        self.released = False

    def release(self) -> None:
        self.released = True


def context_window(requested: int | None) -> int:
    """TextHost.context_window stand-in: a 4096-token default, no maximum."""
    return 4096 if requested is None else requested


def reasoning_allowance(reasoning: str | None, budget: int | None = None) -> int:
    """TextHost.reasoning_allowance stand-in: a model that does not reason."""
    return 0


def ready_future() -> Future:
    future: Future = Future()
    future.set_result(None)
    return future


@contextmanager
def admitted(ticket: FakeTicket):
    try:
        # Like RuntimeAdmission.use: the model is "loaded", then the job's clock starts.
        if getattr(ticket, "on_loaded", None) is not None:
            ticket.on_loaded()
        yield None
    finally:
        ticket.release()


def facade(**overrides: object) -> SimpleNamespace:
    states = {name: {"state": "ready", "loaded": False, "warm": False}
              for name in ("agentic", "tts", "stt", "image", "object_3d", "image_to_3d",
                           "animation")}
    return SimpleNamespace(
        **{ "config": OrchestratorConfig(),
            "resolved": SimpleNamespace(to_dict=lambda: {"selections": {}}, selections={}),
            "capabilities": lambda: {"capabilities": states, "provisioning": {}},
            "ensure_model": lambda modality: None,
            "request": lambda capability: nullcontext(),
            "prepare": lambda capability: ready_future(),
            "admit": lambda capability, reserve=(), protected=(), keep=(): FakeTicket(
                capability),
            "admitted": admitted,
            **overrides},
    )