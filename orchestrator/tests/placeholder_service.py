"""A standalone service with stand-in models: the real process, API, sockets and queue, but
no GPU, no downloads and hardly any memory. Two of them on one PC (see ``test_peers.py``)::

    python tests/placeholder_service.py --port 5011 --store-root <empty folder A>
    python tests/placeholder_service.py --port 5012 --store-root <empty folder B>

``--seconds`` is how long each stand-in job takes.
"""

from __future__ import annotations

import sys
import time
from pathlib import Path
from types import SimpleNamespace
from typing import Any

sys.path[:0] = [str(Path(__file__).resolve().parents[1]), str(Path(__file__).resolve().parent)]

from orchestrator import service  # noqa: E402
from orchestrator.visual_placeholder import PLACEHOLDER_PIPELINES  # noqa: E402
from orchestrator.visual_placeholder import PlaceholderVisualBackend  # noqa: E402
from service_fakes import context_window, facade, reasoning_allowance  # noqa: E402

SLOTS = {"agentic": 2, "object_3d": 5, "image_to_3d": 2, "animation": 3}


class PlaceholderText:
    """Answers with the port it runs on; with tools it calls the first one once."""

    loaded_model_id = "placeholder-text"
    context_window = staticmethod(context_window)
    reasoning_allowance = staticmethod(reasoning_allowance)

    def __init__(self, port: str, seconds: float) -> None:
        self.port, self.seconds = port, seconds

    def count_tokens(self, text: str) -> int:
        return len(text) // 4

    def image_tokens(self, images: list[Any]) -> int:
        return 100 * len(images)

    def _wait(self, should_stop: Any) -> None:
        end = time.monotonic() + self.seconds
        while time.monotonic() < end and not should_stop():
            time.sleep(0.02)

    def _answer(self, messages: list[dict[str, Any]]) -> str:
        return f"{self.port} heard {len(messages)} messages."

    def stream_chat(self, messages: list, *, should_stop: Any, json_schema: Any, **_: Any) -> Any:
        self._wait(should_stop)
        yield '{"port": ' + self.port + "}"

    def stream_chat_with_tools(self, messages: list, registry: Any, *, on_text: Any,
                               should_stop: Any, **_: Any) -> tuple[str, list[Any]]:
        self._wait(should_stop)
        calls = []
        text = self._answer(messages)
        if registry.specs():
            name = registry.specs()[0]["function"]["name"]
            result = registry.invoke(name, {"item": "sword"})
            calls.append(SimpleNamespace(id="call-1"))
            registry.results_delivered(calls)
            text += f" The game said {result['message']}."
        for word in text.split(" "):
            on_text(word + " ")
        return text, calls


class Visuals:
    """The facade's picture, 3D and animation calls on the instant CPU placeholders."""

    def __init__(self, seconds: float) -> None:
        self.backend, self.seconds = PlaceholderVisualBackend(), seconds

    def _run(self, method: str, *args: Any, ticket: Any, should_stop: Any, **options: Any) -> None:
        ticket.on_loaded()
        end = time.monotonic() + self.seconds
        while time.monotonic() < end and not should_stop():
            time.sleep(0.02)
        getattr(self.backend, method)(*args, pipeline_id="", **options)

    def generate_image(self, text: str, output: Path, **options: Any) -> None:
        self._run("generate_image", text, output, **options)

    def generate_3d(self, image: Path, output: Path, *, subject: str, **options: Any) -> None:
        self._run("generate_3d", image, output, **options)

    def animate_3d(self, mesh: Path, output: Path, **options: Any) -> None:
        self._run("animate_3d", mesh, output, **options)


def machine() -> dict[str, Any]:
    """A PC that is as real as the models."""
    sizes = {"agentic": (12.4, 13.9), "image": (2.2, 1.8), "object_3d": (5.2, 1.4)}
    names = {"agentic": "qwen4-35b-a3b-ud-q4kxl:cuda", "image": "dreamshaper-8:cuda",
             "object_3d": "dust-research-v1-4b-q4km:cuda"}
    return {"gpu": "Stand-in GPU", "vram": {"total_gib": 24.0, "limit_gib": 20.0},
            "ram": {"total_gib": 32.0, "limit_gib": 24.0},
            "models": [{"role": role, "model": names[role], "loading": False, "vram_gib": vram,
                        "ram_gib": ram, "measured": True, "slots": SLOTS.get(role, 1)}
                       for role, (vram, ram) in sizes.items()]}


def main(arguments: list[str]) -> int:
    seconds = 0.5
    if "--seconds" in arguments:
        at = arguments.index("--seconds")
        seconds = float(arguments[at + 1])
        del arguments[at:at + 2]
    port = arguments[arguments.index("--port") + 1]
    roles = {"agentic": "placeholder-text", **PLACEHOLDER_PIPELINES}
    selections = {role: SimpleNamespace(id=name, parallel_jobs=SLOTS.get(role, 1))
                  for role, name in roles.items()}
    states = {role: {"state": "ready", "loaded": True, "pipeline_id": name, "vision": True}
              for role, name in roles.items()}
    states.update({role: {"state": "unsupported"} for role in ("tts", "stt")})
    visuals = Visuals(seconds)

    def load(self: Any) -> dict[str, Any]:
        self.facade = facade(
            stop=lambda: None, regrow=lambda: None, loaded=lambda role: True,
            price=lambda role: 0.0, inspection=machine,
            text=PlaceholderText(port, seconds),
            resolved=SimpleNamespace(selections=selections, to_dict=lambda: {}),
            capabilities=lambda: {"capabilities": states, "provisioning": {}},
            generate_image=visuals.generate_image, generate_3d=visuals.generate_3d,
            animate_3d=visuals.animate_3d)
        return {"probe": {"gpus": []}, "planned": {}, "actual": {}}

    service._Runtime._load_profile = load
    return service.main(["--standalone", *arguments])


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
