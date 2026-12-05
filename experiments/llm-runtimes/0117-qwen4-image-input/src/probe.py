"""Raw llama-server probes for Qwen4 image input (projector placement, tokens, tool shapes).

One llama-server per run, always killed on exit. Stdlib only. Windows (nvidia-smi).

    python src/probe.py --name gpu --projector gpu --ncmoe 20 --sizes --tools
    python src/probe.py --name cpu --projector cpu --ncmoe 20 --sizes
    python src/probe.py --name none --projector none --ncmoe 20

``--sizes`` sends the test scene at several sizes (plus the Unity-doc JPEG/WebP
samples when present) with ``max_tokens`` 1 and ``cache_prompt`` false, and records
prompt tokens (minus a text-only baseline = image tokens) and the encode/decode
times llama-server logs. ``--tools`` tries the shapes a tool result image can
take in the conversation.
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))
from test_images import Canvas, render, scene  # noqa: E402

HERE = Path(__file__).resolve().parent.parent
RESULTS = HERE / "results"
MODELS = Path(os.environ["LOCALAPPDATA"]) / "EchoCradle" / "models"
BIN = MODELS / "runtime-llama.cpp-b13007-win-cuda-12.4-x64" / "llama-server.exe"
QWEN = MODELS / "qwen4-35b-a3b-ud-q4kxl" / "UD-Q4_K_XL" / \
    "Qwen4-35B-A3B-UD-Q4_K_XL-00001-of-00002.gguf"
MMPROJ = MODELS / "qwen4-35b-a3b-ud-q4kxl" / "mmproj-F16.gguf"
UNITY_DOCS = Path(r"C:\Program Files\Unity\Hub\Editor\6000.6.3f1\Editor\Data\Documentation"
                  r"\en\uploads\Main")
PORT = 18117
OFF = {"chat_template_kwargs": {"reasoning_effort": "off", "enable_thinking": False},
       "temperature": 0.7, "top_p": 0.8, "top_k": 20, "min_p": 0, "presence_penalty": 1.5}
HIGH = {"chat_template_kwargs": {"reasoning_effort": "high"},
        "temperature": 1.0, "top_p": 0.95, "top_k": 20, "min_p": 0, "presence_penalty": 0}


def gpu_used_mib() -> int:
    out = subprocess.run(["nvidia-smi", "--query-gpu=memory.used",
                          "--format=csv,noheader,nounits"],
                         capture_output=True, text=True, check=True).stdout
    return int(out.strip().splitlines()[0])


def post(path: str, body: dict[str, Any], timeout: float = 900) -> dict[str, Any]:
    request = urllib.request.Request(f"http://127.0.0.1:{PORT}{path}",
                                     data=json.dumps(body).encode(),
                                     headers={"Content-Type": "application/json"})
    start = time.perf_counter()
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            data = json.loads(response.read())
    except urllib.error.HTTPError as exc:
        data = {"http_error": exc.code, "body": exc.read().decode(errors="replace")[:1500]}
    data["_wall_s"] = round(time.perf_counter() - start, 3)
    return data


def data_uri(data: bytes, media_type: str) -> dict[str, Any]:
    return {"type": "image_url",
            "image_url": {"url": f"data:{media_type};base64,{base64.b64encode(data).decode()}"}}


def brief(response: dict[str, Any]) -> dict[str, Any]:
    if "choices" not in response:
        return response
    message = response["choices"][0]["message"]
    timings = response.get("timings", {})
    return {"content": (message.get("content") or "")[:500],
            "reasoning_chars": len(message.get("reasoning_content") or ""),
            "tool_calls": message.get("tool_calls"),
            "finish": response["choices"][0].get("finish_reason"),
            "prompt_n": timings.get("prompt_n"), "prompt_ms": round(timings.get("prompt_ms", 0)),
            "gen_n": timings.get("predicted_n"),
            "usage": response.get("usage"), "wall_s": response.get("_wall_s")}


class Server:
    def __init__(self, args: list[str], log: Path) -> None:
        self.cmd, self.log = [str(BIN), *args], log

    def __enter__(self) -> Server:
        self.gpu0 = gpu_used_mib()
        self.handle = self.log.open("w", encoding="utf-8", errors="replace")
        self.handle.write("CMD: " + subprocess.list2cmdline(self.cmd) + "\n")
        self.handle.flush()
        self.start = time.perf_counter()
        self.process = subprocess.Popen(self.cmd, cwd=str(BIN.parent), stdout=self.handle,
                                        stderr=subprocess.STDOUT)
        return self

    def wait_healthy(self, timeout: float = 900) -> float:
        deadline = time.time() + timeout
        while time.time() < deadline:
            if self.process.poll() is not None:
                raise RuntimeError(f"llama-server exited with {self.process.returncode}")
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{PORT}/health", timeout=2) as r:
                    if r.status == 200:
                        return round(time.perf_counter() - self.start, 1)
            except (urllib.error.URLError, OSError):
                pass
            time.sleep(0.5)
        raise RuntimeError("llama-server did not become healthy")

    def log_text(self) -> str:
        self.handle.flush()
        return self.log.read_text(encoding="utf-8", errors="replace")

    def __exit__(self, *exc: Any) -> None:
        if self.process.poll() is None:
            self.process.kill()
            self.process.wait(timeout=60)
        self.handle.close()


_ENCODED = re.compile(r"image slice encoded in (\d+) ms")
_DECODED = re.compile(r"image decoded \(batch \d+/\d+\) in (\d+) ms")


def timed_image(server: Server, image: dict[str, Any], baseline: int) -> dict[str, Any]:
    before = len(server.log_text())
    response = post("/v1/chat/completions", {
        "messages": [{"role": "user", "content": [
            {"type": "text", "text": "Describe the image."}, image]}],
        "max_tokens": 1, "cache_prompt": False, **OFF})
    log = server.log_text()[before:]
    result = brief(response)
    result["image_tokens"] = (result["prompt_n"] - baseline
                              if isinstance(result.get("prompt_n"), int) else None)
    result["encode_ms"] = [int(v) for v in _ENCODED.findall(log)]
    result["decode_ms"] = [int(v) for v in _DECODED.findall(log)]
    return result


def sizes(server: Server, out: dict[str, Any]) -> None:
    text_only = brief(post("/v1/chat/completions", {
        "messages": [{"role": "user", "content": [{"type": "text",
                                                   "text": "Describe the image."}]}],
        "max_tokens": 1, "cache_prompt": False, **OFF}))
    baseline = text_only["prompt_n"]
    out["text_only_prompt_n"] = baseline
    rows: dict[str, Any] = {}
    for width, height in ((32, 32), (64, 64), (256, 256), (512, 512), (1024, 768),
                          (1280, 720), (1920, 1080), (2048, 2048), (4096, 256)):
        png = scene(width, height) if min(width, height) >= 64 else Canvas(
            width, height, (220, 30, 30)).png()
        rows[f"{width}x{height}"] = {"bytes": len(png),
                                     **timed_image(server, data_uri(png, "image/png"), baseline)}
        print(f"{width}x{height}", rows[f"{width}x{height}"], flush=True)
    # Format samples: the scene re-encoded by make_formats.py (Pillow from another
    # venv) plus an extended (VP8X + alpha) WebP from the Unity documentation.
    for path, media in ((RESULTS / "scene.jpg", "image/jpeg"),
                        (RESULTS / "scene_progressive.jpg", "image/jpeg"),
                        (RESULTS / "scene_lossy.webp", "image/webp"),
                        (RESULTS / "scene_lossless.webp", "image/webp"),
                        (UNITY_DOCS / "xr_origin_diagram.webp", "image/webp")):
        name = path.name
        if path.is_file():
            data = path.read_bytes()
            rows[name] = {"bytes": len(data),
                          **timed_image(server, data_uri(data, media), baseline)}
            print(name, rows[name], flush=True)
    # Repeat 1024x768 three times for a timing spread.
    png = scene(1024, 768)
    rows["1024x768_repeat"] = [timed_image(server, data_uri(png, "image/png"), baseline)
                               for _ in range(3)]
    out["sizes"] = rows


TOOL = {"type": "function", "function": {
    "name": "render_scene", "description": "Render the current Blender scene to a PNG.",
    "parameters": {"type": "object", "properties": {}, "required": []}}}


def tools(out: dict[str, Any]) -> None:
    png = render(1024, 768)
    question = {"role": "user", "content": "Render the scene with the tool, then tell me what "
                                           "object is in the render, its colour, and the "
                                           "caption text."}
    first = post("/v1/chat/completions", {"messages": [question], "tools": [TOOL],
                                          "tool_choice": "auto", "max_tokens": 256, **OFF})
    out["tool_first"] = brief(first)
    try:
        assistant = first["choices"][0]["message"]
        call = assistant["tool_calls"][0]
    except (KeyError, IndexError, TypeError):
        out["tool_error"] = "no tool call"
        return
    assistant = {k: assistant[k] for k in ("role", "content", "tool_calls") if k in assistant}
    shapes = {
        # A: image parts directly inside the tool message.
        "A_tool_parts": [assistant, {"role": "tool", "tool_call_id": call["id"], "content": [
            {"type": "text", "text": '{"ok":true,"image":1}'}, data_uri(png, "image/png")]}],
        # B: tool text, then a user message carrying the image.
        "B_tool_then_user": [assistant,
                             {"role": "tool", "tool_call_id": call["id"],
                              "content": '{"ok":true,"image":1}'},
                             {"role": "user", "content": [
                                 {"type": "text", "text": "Image 1 returned by render_scene:"},
                                 data_uri(png, "image/png")]}],
    }
    for name, tail in shapes.items():
        for mode, params in (("off", OFF), ("high", HIGH)):
            body = {"messages": [question, *tail], "tools": [TOOL], "tool_choice": "auto",
                    "max_tokens": 4096 if mode == "high" else 256, **params}
            result = brief(post("/v1/chat/completions", body))
            out[f"{name}_{mode}"] = result
            print(name, mode, result, flush=True)
    # Template rendering of each shape (what the model actually sees).
    for name, tail in shapes.items():
        rendered = post("/apply-template", {"messages": [question, *tail], "tools": [TOOL],
                                            **{k: v for k, v in OFF.items()
                                               if k == "chat_template_kwargs"}})
        out[f"{name}_template"] = (rendered.get("prompt") or rendered)
    # Text-only tokenize of the serialized request vs. real prompt_n (budget check basis).
    serialized = json.dumps({"messages": [question, *shapes["B_tool_then_user"]],
                             "tools": [TOOL]})
    out["tokenize_serialized"] = len(post("/tokenize", {"content": serialized})["tokens"])


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--name", required=True)
    parser.add_argument("--projector", choices=("gpu", "cpu", "none"), default="gpu")
    parser.add_argument("--ncmoe", type=int, default=20)
    parser.add_argument("--ctx", type=int, default=32768)
    parser.add_argument("--sizes", action="store_true")
    parser.add_argument("--tools", action="store_true")
    parser.add_argument("extra", nargs="*")
    args = parser.parse_args()
    RESULTS.mkdir(exist_ok=True)
    command = ["-m", str(QWEN), "--port", str(PORT), "-ngl", "99", "-c", str(args.ctx),
               "-np", "1", "--reasoning-format", "deepseek", "--cache-ram", "1024",
               "--ctx-checkpoints", "8", "--host", "127.0.0.1", "--jinja", "--fit", "off",
               "--n-cpu-moe", str(args.ncmoe), "--override-tensor", "per_layer_token_embd=CPU"]
    if args.projector != "none":
        command += ["--mmproj", str(MMPROJ)]
        if args.projector == "cpu":
            command.append("--no-mmproj-offload")
    command += args.extra
    out: dict[str, Any] = {"name": args.name, "cmd": command}
    with Server(command, RESULTS / f"{args.name}.log") as server:
        out["load_s"] = server.wait_healthy()
        time.sleep(2)
        out["vram_delta_gib"] = round((gpu_used_mib() - server.gpu0) / 1024, 3)
        print("loaded", out["load_s"], "s, VRAM delta", out["vram_delta_gib"], flush=True)
        if args.sizes:
            sizes(server, out)
        if args.tools:
            tools(out)
        out["vram_delta_after_gib"] = round((gpu_used_mib() - server.gpu0) / 1024, 3)
        log = server.log_text()
        out["log_mtmd"] = [line for line in log.splitlines()
                           if re.search(r"mtmd|clip_|mmproj|image_min|image_max|n_patches|"
                                        r"Qwen-VL|vision", line)][:60]
    (RESULTS / f"{args.name}.json").write_text(json.dumps(out, indent=1), encoding="utf-8")
    print(json.dumps({k: v for k, v in out.items() if k not in ("sizes", "log_mtmd")},
                     indent=1)[:6000])


if __name__ == "__main__":
    main()
