"""A window that shows what the running orchestrator and the ones connected to it do.

``python -m orchestrator.inspector [--port 5010]``

Left: the queue. Running jobs are at the bottom, the next one is just above them. Right: each
PC with its VRAM and RAM to scale, the part the orchestrator may use (darker) and the loaded
models in it. A line leads from each job to its model; a dashed one shows where a waiting job
would run as things are now. Pointing at a model shows its jobs.

It only looks: it starts no orchestrator and loads nothing, and its token opens nothing but
``GET /v1/inspection`` (``service_token.py``). The picture is built by ``build`` without a
window, so it can be tested.
"""

from __future__ import annotations

import argparse
import json
import queue
import sys
import threading
import time
import urllib.error
import urllib.request
from collections.abc import Callable
from dataclasses import dataclass, field
from typing import Any

from .service_token import Inspectable, inspectable

REFRESH_SECONDS = 5.0
ANSWER_SECONDS = 15.0

# -- asking ------------------------------------------------------------------------------


class NoOrchestrator(Exception):
    """Nothing to show; the message says why."""


_direct = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def ask(service: Inspectable) -> dict[str, Any]:
    request = urllib.request.Request(f"http://127.0.0.1:{service.port}/v1/inspection",
                                     headers={"Authorization": f"Bearer {service.token}"})
    with _direct.open(request, timeout=ANSWER_SECONDS) as answer:
        return json.load(answer)


def look(port: int | None) -> tuple[int, dict[str, Any]]:
    """The port and the view of the wanted (or newest) orchestrator on this PC."""
    found = [one for one in inspectable() if port in (None, one.port)]
    for service in found:
        try:
            return service.port, ask(service)
        except (OSError, ValueError):  # URLError is an OSError.
            continue
    if found:
        raise NoOrchestrator("The orchestrator does not answer. Trying again.")
    where = "" if port is None else f" on port {port}"
    raise NoOrchestrator(f"No orchestrator is running{where}. This window waits for one.")


# -- words -------------------------------------------------------------------------------

ROLES = {"agentic": "text and talk", "tts": "text to speech", "stt": "speech to text",
         "decision": "quick decisions", "image": "pictures", "object_3d": "3D objects",
         "image_to_3d": "3D characters", "animation": "animations"}
_JOBS = {"agentic": "Write", "tts": "Speak", "stt": "Listen", "image": "Picture",
         "object_3d": "Object", "image_to_3d": "3D character", "animation": "Animation"}
_ENDINGS = {"picture", "mesh", "animation", "image"}
_STATES = {"starting": "starting", "draining": "stopping", "stopped": "stopped",
           "failed": "did not start"}


def model_name(pipeline: str) -> str:
    """``qwen4-35b-a3b-ud-q4kxl:cuda`` -> ``Qwen4``."""
    word = pipeline.partition(":")[0].partition("-")[0]
    return word[:1].upper() + word[1:]


def title(job: dict[str, Any]) -> str:
    """``old-tavern-picture`` -> ``Picture: old tavern``."""
    word = _JOBS.get(job["role"], job["kind"])
    if job["role"] == "agentic" and job["priority"] == "interactive":
        word = "Talk"
    about = job.get("ref") or (job.get("task") or "").partition("/")[2]
    if about or job.get("conversation"):
        parts = (about or job["conversation"]).replace("_", "-").replace(":", "-").split("-")
        if len(parts) > 1 and parts[-1] in _ENDINGS:
            parts.pop()
        about = " ".join(part for part in parts if part)
    return f"{word}: {about or job['spoken']}" if about or job.get("spoken") else word


def duration(seconds: float) -> str:
    seconds = max(0, int(seconds))
    return f"{seconds} s" if seconds < 60 else f"{seconds // 60} min {seconds % 60} s"


def status(job: dict[str, Any], jobs: dict[str, dict[str, Any]]) -> str:
    took = duration(job["seconds"])
    if job["state"] == "running":
        text = (f"stopping, {took}" if job["stopping"] else
                f"its model loads, {took}" if job["loading"] else f"running for {took}")
        return text + (", for a friend" if job["from_friend"] else "")
    wait = job.get("wait") or {}
    reason = wait.get("reason")
    if reason == "dependency":
        first = next((jobs[key] for key in wait.get("jobs", ()) if key in jobs), None)
        why = f"after {title(first)}" if first is not None else "after another job"
    elif reason == "queued_behind":
        other = jobs.get(wait.get("job", ""))
        why = f"behind {title(other)}" if other is not None else "behind another job"
    elif reason == "resources":
        kind = {"vram": "VRAM", "ram": "RAM"}.get(wait.get("resource", ""), "memory")
        why = f"needs more {kind}"
    else:
        why = {"model_busy": "its model is busy", "provisioning": "its model is not ready",
               "restore": "another model comes back first"}.get(reason or "", "next")
    return f"{why}, {took}"


# -- the picture -------------------------------------------------------------------------

TEXT, MUTED, LINE, PAGE = "#1f1f1d", "#62615c", "#8a8984", "#ffffff"
TOTAL, ALLOWED = "#e9e8e4", "#c6c4bd"
#: fill, outline, text, second text. ``busy``: a job runs; ``idle``: none does.
BUSY = ("#d5f1e6", "#0f6e56", "#04342c", "#0f6e56")
IDLE = ("#fafaf8", "#77766f", "#2c2c2a", "#5f5e5a")
RUNNING_LINE = "#1d9e75"

MARGIN, QUEUE, GAP = 18.0, 310.0, 120.0
JOB, PITCH = 42.0, 50.0
VRAM_X, VRAM, RAM_X, RAM, CARD = 18.0, 180.0, 306.0, 130.0, 560.0
#: Height of one GiB, unless a PC has so much memory that it must shrink.
GIB, TALLEST = 7.0, 340.0
#: Lowest block that holds its name; smaller ones are named beside it.
NAMED = 14.0


@dataclass(frozen=True)
class Shape:
    kind: str  # box, text, line, curve, dot
    points: tuple[float, ...]
    fill: str = ""
    outline: str = ""
    text: str = ""
    size: int = 12
    bold: bool = False
    anchor: str = "w"
    width: float = 1.0
    dashed: bool = False


@dataclass
class Picture:
    width: float = 0.0
    height: float = 0.0
    shapes: list[Shape] = field(default_factory=list)
    #: Where the mouse finds something: (x0, y0, x1, y1, key), the last match counts.
    spots: list[tuple[float, float, float, float, str]] = field(default_factory=list)
    #: What to show beside the mouse for a key; the first line is the heading.
    hints: dict[str, list[str]] = field(default_factory=dict)

    def find(self, x: float, y: float) -> str | None:
        return next((key for x0, y0, x1, y1, key in reversed(self.spots)
                     if x0 <= x <= x1 and y0 <= y <= y1), None)


Measure = Callable[[str, int, bool], float]


def _roughly(text: str, size: int, bold: bool) -> float:
    return len(text) * size * (0.58 if bold else 0.54)


def _fit(text: str, width: float, size: int, bold: bool, measure: Measure) -> str:
    if measure(text, size, bold) <= width:
        return text
    while text and measure(text + "…", size, bold) > width:
        text = text[:-1]
    return text.rstrip() + "…"


def _faded(color: str) -> str:
    """Mixed with the page, for everything that the pointed-at thing has nothing to do with."""
    if not color:
        return color
    parts = [int(color[i:i + 2], 16) for i in (1, 3, 5)]
    return "#" + "".join(f"{round(part * 0.22 + 255 * 0.78):02x}" for part in parts)


def places(view: dict[str, Any]) -> list[dict[str, Any]]:
    """This PC, then the connected ones, each with the ``id`` that jobs name it by."""
    here = {"id": None, "name": "This PC", "kind": "here", "reachable": True,
            "state": view["state"], "machine": view["machine"], "running": view["running"]}
    return [here, *({**place, "id": place["name"]} for place in view["places"])]


def build(view: dict[str, Any], *, height: float = 0.0, focus: str | None = None,
          measure: Measure = _roughly) -> Picture:
    """The whole picture of one answer of ``GET /v1/inspection``.

    ``height``: of the window, so that the running jobs stand at its bottom. ``focus``: the
    spot under the mouse; what does not belong to it is faded."""
    picture = Picture()
    jobs = {job["id"]: job for job in view["jobs"]}
    pcs = places(view)

    def key_of(job: dict[str, Any]) -> str:
        known = any(pc["id"] == job["place"] and _model(pc, job["role"]) for pc in pcs)
        return f"{'model' if known else 'absent'}|{job['place'] or ''}|{job['role']}"

    def related(key: str) -> bool:
        if focus is None or key == focus:
            return True
        if focus.startswith("job|"):
            return key == key_of(jobs[focus[4:]])
        return key.startswith("job|") and key_of(jobs[key[4:]]) == focus

    if focus is not None and focus.startswith("job|") and focus[4:] not in jobs:
        focus = None

    def add(shape: Shape, key: str | None = None) -> None:
        if focus is not None and key is not None and not related(key):
            shape = Shape(**{**vars(shape), "fill": _faded(shape.fill),
                             "outline": _faded(shape.outline)})
        picture.shapes.append(shape)

    def text(x: float, y: float, words: str, *, size: int = 12, bold: bool = False,
             color: str = TEXT, anchor: str = "w", room: float | None = None,
             key: str | None = None) -> None:
        if room is not None:
            words = _fit(words, room, size, bold, measure)
        add(Shape("text", (x, y), fill=color, text=words, size=size, bold=bold,
                  anchor=anchor), key)

    # The PCs, top to bottom. ``targets``: where the lines to a model (or its absence) end.
    biggest = max([size["total_gib"] for pc in pcs if pc["machine"]
                   for size in (pc["machine"]["vram"], pc["machine"]["ram"]) if size], default=1)
    scale = min(GIB, TALLEST / biggest)
    targets: dict[str, tuple[float, float, float, bool]] = {}
    left = MARGIN + QUEUE + GAP
    top = MARGIN
    for pc in pcs:
        top = _card(picture, add, text, pc, left, top, scale, view["jobs"], key_of, targets) + 14
    bottom = top - 14
    picture.width = left + CARD + MARGIN

    # The queue, from the bottom up: running jobs, the next one, and as many as fit.
    running = [job for job in view["jobs"] if job["state"] == "running"]
    waiting = [job for job in view["jobs"] if job["state"] == "queued"]
    bottom = max(bottom, height - MARGIN, MARGIN + 130 + max(1, len(running)) * PITCH)
    picture.height = bottom + MARGIN
    first = bottom - max(1, len(running)) * PITCH + (PITCH - JOB)
    room = int((first - 34 - (MARGIN + 30)) // PITCH)
    shown = waiting if len(waiting) <= room else waiting[:max(0, room - 1)]
    rows: list[tuple[dict[str, Any], float]] = []
    text(MARGIN, MARGIN + 8, f"Waiting ({len(waiting)})", size=14, bold=True)
    if not waiting:
        text(MARGIN, MARGIN + 34, "No job waits.", color=MUTED)
    above = first - 34
    for index, job in enumerate(shown):
        rows.append((job, above - (index + 1) * PITCH + (PITCH - JOB) / 2))
    if len(shown) < len(waiting):
        text(MARGIN, above - len(shown) * PITCH - 16,
             f"and {len(waiting) - len(shown)} more behind them", color=MUTED)
    add(Shape("line", (MARGIN, first - 32, MARGIN + QUEUE, first - 32), fill=LINE))
    text(MARGIN, first - 16, f"Running ({len(running)})", size=14, bold=True)
    if not running:
        text(MARGIN, first + 14, "No job runs.", color=MUTED)
    rows += [(job, first + index * PITCH) for index, job in enumerate(running)]

    ending: dict[str, int] = {}
    for job, y in rows:
        _job(picture, add, text, job, y, status(job, jobs), key_of(job), targets, ending)
    return picture


def _model(pc: dict[str, Any], role: str) -> dict[str, Any] | None:
    models = (pc["machine"] or {}).get("models", ())
    return next((model for model in models if model["role"] == role), None)


def _job(picture: Picture, add: Callable[..., None], text: Callable[..., None],
         job: dict[str, Any], y: float, words: str, target: str,
         targets: dict[str, tuple[float, float, float, bool]], ending: dict[str, int]) -> None:
    key = f"job|{job['id']}"
    busy = job["state"] == "running"
    look_ = BUSY if busy else IDLE
    right, middle = MARGIN + QUEUE, y + JOB / 2
    if target in targets:
        x, aim, high, below = targets[target]
        color, width = (RUNNING_LINE, 2.0) if busy else (LINE, 1.3)
        number = ending[target] = ending.get(target, 0) + 1
        if below:  # RAM only: pass under the VRAM and come up from below.
            floor = aim + 11
            add(Shape("curve", (right, middle, right + 60, middle, right + 50, floor,
                                right + GAP, floor), fill=color, width=width,
                      dashed=not busy), key)
            add(Shape("line", (right + GAP, floor, x, floor, x, aim), fill=color, width=width,
                      dashed=not busy), key)
        else:
            aim += max(-high / 3, min(high / 3, (number - 2) * 7.0))
            add(Shape("curve", (right, middle, right + 75, middle, x - 75, aim, x, aim),
                      fill=color, width=width, dashed=not busy), key)
            add(Shape("dot", (x, aim, 3.5), fill=color), key)
    add(Shape("box", (MARGIN, y, right, y + JOB), fill=look_[0], outline=look_[1]), key)
    text(MARGIN + 10, y + 13, title(job), size=13, bold=True, color=look_[2], room=QUEUE - 20,
         key=key)
    text(MARGIN + 10, y + 30, words, size=11, color=look_[3], room=QUEUE - 20, key=key)
    picture.spots.append((MARGIN, y, right, y + JOB, key))
    picture.hints[key] = [title(job), words,
                          {"interactive": "For the player, before everything else",
                           "blocking": "A loading screen waits for it",
                           "background": "In the background"}[job["priority"]]]


def _card(picture: Picture, add: Callable[..., None], text: Callable[..., None],
          pc: dict[str, Any], x: float, top: float, scale: float, jobs: list[dict[str, Any]],
          key_of: Callable[[dict[str, Any]], str],
          targets: dict[str, tuple[float, float, float, bool]]) -> float:
    """One PC; returns its lower edge."""
    machine, place = pc["machine"], pc["id"] or ""
    about = {"here": "", "friend": "connected friend", "host": "host of this game"}[pc["kind"]]
    shapes = len(picture.shapes)
    text(x + 18, top + 20, pc["name"], size=14, bold=True, room=CARD - 36)
    absent = {job["role"]: key_of(job) for job in jobs
              if (job["place"] or "") == place and key_of(job).startswith("absent")}
    if machine is None:
        why = (_STATES.get(pc.get("state", ""), "shares no figures") if pc["reachable"]
               else "does not answer")
        text(x + 18, top + 38, ", ".join(filter(None, (about, why))), color=MUTED)
        floor = top + 52
    else:
        text(x + 18, top + 38, ", ".join(filter(None, (about, machine["gpu"] or "no GPU"))),
             color=MUTED, room=CARD - 36)
        sizes = [size["total_gib"] for size in (machine["vram"], machine["ram"]) if size]
        floor = top + 76 + max(sizes) * scale
        for bar, width, name, size, field_ in (
                (VRAM_X, VRAM, "VRAM", machine["vram"], "vram_gib"),
                (RAM_X, RAM, "RAM", machine["ram"], "ram_gib")):
            if size:
                _bar(picture, add, text, pc, x + bar, floor, width, name, size, field_, scale,
                     targets)
        floor += 18
    if absent:
        width = CARD - 2 * VRAM_X
        add(Shape("box", (x + VRAM_X, floor, x + VRAM_X + width, floor + 24), fill=PAGE,
                  outline=LINE, dashed=True))
        words = ", ".join(ROLES.get(role, role) for role in absent)
        text(x + VRAM_X + 10, floor + 12, words if machine is None else f"not loaded: {words}",
             size=11, color=MUTED, room=width - 20)
        for role, key in absent.items():
            targets[key] = (x + VRAM_X, floor + 12, 12.0, False)
        floor += 34
    # Behind everything else of the card.
    picture.shapes.insert(shapes, Shape("box", (x, top, x + CARD, floor + 4), outline=LINE))
    return floor + 4


def _bar(picture: Picture, add: Callable[..., None], text: Callable[..., None],
         pc: dict[str, Any], x: float, floor: float, width: float, name: str,
         size: dict[str, float], amount: str, scale: float,
         targets: dict[str, tuple[float, float, float, bool]]) -> None:
    """One kind of memory: all of it, the allowed part, and the models stacked in that."""
    machine, place = pc["machine"], pc["id"] or ""
    models = [model for model in machine["models"] if model[amount] > 0]
    used = sum(model[amount] for model in models)
    total, allowed = size["total_gib"] * scale, size["limit_gib"] * scale
    text(x, floor - total - 10, f"{name}  {used:.1f} of {size['total_gib']:.1f} GB")
    add(Shape("box", (x, floor - total, x + width, floor), fill=TOTAL, outline=LINE))
    add(Shape("box", (x, floor - allowed, x + width, floor), fill=ALLOWED))
    if total - allowed >= 15:
        text(x + 6, floor - allowed - 8, f"may use {size['limit_gib']:.1f}", size=11, color=MUTED)
    # Small ones first: their names stand beside the bar, at its foot.
    y, label = floor, floor - 2
    for model in sorted(models, key=lambda model: model[amount]):
        key = f"model|{place}|{model['role']}"
        busy = pc["running"].get(model["role"], 0) > 0
        look_ = BUSY if busy else IDLE
        high = model[amount] * scale
        y -= high
        add(Shape("box", (x + 3, y, x + width - 3, y + max(high - 1, 1.5)), fill=look_[0],
                  outline=look_[1], dashed=not model["measured"]), key)
        words = f"{model_name(model['model'])}  {model[amount]:.1f}"
        if high >= NAMED:
            text(x + 10, y + high / 2, words, size=12 if high >= 17 else 11, color=look_[2],
                 room=width - 20, key=key)
        else:
            label = min(label, y + high / 2)
            add(Shape("line", (x + width - 3, y + high / 2, x + width + 7, label), fill=LINE),
                key)
            text(x + width + 10, label, words, size=11, key=key)
            picture.spots.append((x + width, label - 7, x + width + 100, label + 7, key))
            label -= 14
        picture.spots.append((x + 3, y, x + width - 3, y + high, key))
        picture.hints[key] = _model_hint(pc, model)
        if amount == "vram_gib":
            targets[key] = (x + 3, y + high / 2, high, False)
        elif key not in targets:
            targets[key] = (x + 14 + 9 * len(targets), floor, 0.0, True)


def _model_hint(pc: dict[str, Any], model: dict[str, Any]) -> list[str]:
    return [f"{model_name(model['model'])}, {ROLES.get(model['role'], model['role'])}",
            model["model"].partition(":")[0],
            f"VRAM {model['vram_gib']:.1f} GB, RAM {model['ram_gib']:.1f} GB"
            + ("" if model["measured"] else " (estimated)")]


def hint(view: dict[str, Any], picture: Picture, key: str) -> list[str]:
    """The lines beside the mouse; for a model also its jobs."""
    lines = list(picture.hints.get(key, ()))
    if not key.startswith("model|"):
        return lines
    _, place, role = key.split("|", 2)
    pc = next(pc for pc in places(view) if (pc["id"] or "") == place)
    model = _model(pc, role)
    assert model is not None
    mine = [job for job in view["jobs"] if (job["place"] or "") == place and job["role"] == role]
    running = [job for job in mine if job["state"] == "running"]
    count = max(len(running), pc["running"].get(role, 0))
    lines.append("")
    if model["loading"]:
        lines.append("It is being loaded")
    elif role == "decision":
        lines.append("Answers at once, without the queue")
    else:
        lines.append(f"Running now: {count} of {model['slots']}" if count else "No job runs")
    lines += [f"  {title(job)}, {duration(job['seconds'])}" for job in running]
    if count > len(running):
        lines.append(f"  {count - len(running)} of that PC's own")
    waiting = [job for job in mine if job["state"] == "queued"]
    if waiting:
        lines += ["", f"Waiting for it: {len(waiting)}",
                  *(f"  {title(job)}" for job in waiting[:6])]
        if len(waiting) > 6:
            lines.append(f"  and {len(waiting) - 6} more")
    return lines


# -- the window --------------------------------------------------------------------------


class Window:
    """Draws the newest answer; a thread asks, so a slow orchestrator never freezes it."""

    def __init__(self, root: Any, port: int | None) -> None:
        import tkinter as tk
        from tkinter import font

        self.root, self.port = root, port
        self.scale = root.winfo_fpixels("1i") / 96.0
        self.view: dict[str, Any] | None = None
        self.picture = Picture()
        self.focus: str | None = None
        self.mouse: tuple[int, int] | None = None
        self.answers: queue.Queue[tuple[int, dict[str, Any]] | str] = queue.Queue()
        self.closed = threading.Event()
        self._fonts: dict[tuple[int, bool], Any] = {}
        self._new_font = lambda size, bold: font.Font(
            root=root, family="Segoe UI", size=-round(size * self.scale),
            weight="bold" if bold else "normal")
        root.title("EchoCradle Inspector")
        root.configure(background=PAGE)
        foot = tk.Frame(root, background=PAGE)
        foot.pack(side="bottom", fill="x", padx=self._px(MARGIN), pady=(0, self._px(10)))
        self.status = tk.Label(foot, background=PAGE, foreground=MUTED, font=self._font(12, False),
                               text="Looking for an orchestrator")
        self.status.pack(side="left")
        tk.Label(foot, background=PAGE, foreground=MUTED, font=self._font(12, False),
                 text="Green: at work    Dashed line: expected place    "
                      "Dashed edge: memory is estimated").pack(side="right")
        bar = tk.Scrollbar(root, orient="vertical")
        bar.pack(side="right", fill="y")
        self.canvas = tk.Canvas(root, background=PAGE, highlightthickness=0,
                                yscrollcommand=bar.set)
        self.canvas.pack(side="left", fill="both", expand=True)
        bar.configure(command=self._scroll)
        self.canvas.bind("<Motion>", lambda event: self._point(event.x, event.y))
        self.canvas.bind("<Leave>", lambda event: self._point(None, None))
        self.canvas.bind("<Configure>", lambda event: self.draw())
        self.canvas.bind("<MouseWheel>", lambda event: self._scroll(
            "scroll", -1 if event.delta > 0 else 1, "units"))
        root.protocol("WM_DELETE_WINDOW", self.close)
        width = self._px(MARGIN + QUEUE + GAP + CARD + MARGIN + 18)
        high = min(self._px(840), root.winfo_screenheight() - self._px(90))
        root.geometry(f"{min(width, root.winfo_screenwidth())}x{high}")
        threading.Thread(target=self._ask, name="inspector", daemon=True).start()
        self._receive()

    def _px(self, length: float) -> int:
        return round(length * self.scale)

    def _font(self, size: int, bold: bool) -> Any:
        if (size, bold) not in self._fonts:
            self._fonts[size, bold] = self._new_font(size, bold)
        return self._fonts[size, bold]

    def _measure(self, text: str, size: int, bold: bool) -> float:
        return self._font(size, bold).measure(text) / self.scale

    def _ask(self) -> None:
        while not self.closed.is_set():
            try:
                self.answers.put(look(self.port))
            except NoOrchestrator as error:
                self.answers.put(str(error))
            self.closed.wait(REFRESH_SECONDS)

    def _receive(self) -> None:
        if self.closed.is_set():
            return
        answer: tuple[int, dict[str, Any]] | str | None = None
        while not self.answers.empty():
            answer = self.answers.get()
        if isinstance(answer, str):
            self.view = None
            self.status.configure(text=answer)
            self.draw()
        elif answer is not None:
            port, self.view = answer
            self.status.configure(
                text=f"Orchestrator on port {port}, seen {time.strftime('%H:%M:%S')}")
            self.draw()
        self.root.after(100, self._receive)

    def _scroll(self, *how: Any) -> None:
        if self.canvas.winfo_height() < self._px(self.picture.height):
            self.canvas.yview(*how)
            if self.mouse is not None:
                self._point(*self.mouse)

    def _point(self, x: int | None, y: int | None) -> None:
        self.mouse = None if x is None or y is None else (x, y)
        found = self._under_mouse()
        if found != self.focus:
            self.focus = found
            self.draw()
        elif found is not None:
            self._show_hint()

    def _under_mouse(self) -> str | None:
        if self.mouse is None:
            return None
        return self.picture.find(self.mouse[0] / self.scale,
                                 self.canvas.canvasy(self.mouse[1]) / self.scale)

    def draw(self) -> None:
        canvas = self.canvas
        canvas.delete("all")
        if self.view is None:
            self.picture, self.focus = Picture(), None
            canvas.configure(scrollregion=(0, 0, 1, 1))
            return
        height = canvas.winfo_height() / self.scale
        self.picture = build(self.view, height=height, measure=self._measure)
        self.focus = self._under_mouse()  # Things move from one answer to the next.
        if self.focus is not None:
            self.picture = build(self.view, height=height, focus=self.focus,
                                 measure=self._measure)
        for shape in self.picture.shapes:
            self._shape(shape)
        canvas.configure(scrollregion=(0, 0, self._px(self.picture.width),
                                       self._px(self.picture.height)))
        self._show_hint()

    def _shape(self, shape: Shape) -> None:
        canvas = self.canvas
        points = [value * self.scale for value in shape.points]
        dash = (4, 3) if shape.dashed else ()
        if shape.kind == "box":
            canvas.create_rectangle(*points, fill=shape.fill, outline=shape.outline,
                                    width=1 if shape.outline else 0, dash=dash)
        elif shape.kind == "text":
            canvas.create_text(*points, text=shape.text, fill=shape.fill, anchor=shape.anchor,
                               font=self._font(shape.size, shape.bold))
        elif shape.kind == "dot":
            x, y, radius = points
            canvas.create_oval(x - radius, y - radius, x + radius, y + radius, fill=shape.fill,
                               outline="")
        else:
            canvas.create_line(*points, fill=shape.fill, width=shape.width * self.scale,
                               dash=dash, smooth="raw" if shape.kind == "curve" else False,
                               splinesteps=40)

    def _show_hint(self) -> None:
        canvas = self.canvas
        canvas.delete("hint")
        if self.focus is None or self.mouse is None or self.view is None:
            return
        lines = hint(self.view, self.picture, self.focus)
        if not lines:
            return
        pad, step = self._px(10), self._px(17)
        width = max(self._font(12, not number).measure(line)
                    for number, line in enumerate(lines)) + 2 * pad
        high = len(lines) * step + 2 * pad - self._px(3)
        x, y = self.mouse[0] + self._px(16), self.mouse[1] + self._px(16)
        if x + width > canvas.winfo_width():
            x = max(0, self.mouse[0] - self._px(12) - width)
        y = max(0, min(y, canvas.winfo_height() - high - 1)) + canvas.canvasy(0)
        canvas.create_rectangle(x, y, x + width, y + high, fill=PAGE, outline=MUTED, tags="hint")
        for number, line in enumerate(lines):
            canvas.create_text(x + pad, y + pad + number * step, text=line, anchor="nw",
                               fill=TEXT, font=self._font(12, not number), tags="hint")

    def close(self) -> None:
        self.closed.set()
        self.root.destroy()


def main() -> None:
    parser = argparse.ArgumentParser(description="Show what the running orchestrator does")
    parser.add_argument("--port", type=int, help="default: the newest orchestrator on this PC")
    options = parser.parse_args()
    import tkinter as tk

    if sys.platform == "win32":
        import ctypes

        ctypes.windll.shcore.SetProcessDpiAwareness(1)  # Sharp on a scaled screen.
    root = tk.Tk()
    Window(root, options.port)
    root.mainloop()


if __name__ == "__main__":
    main()
