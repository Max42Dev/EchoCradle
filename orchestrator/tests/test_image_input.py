"""Image input for the vision agentic model, without native models.

Covers image validation (types by magic bytes, limits, dimensions), message and
tool-result conversion to llama-server parts, the wire protocol's image parts,
TextHost payloads and tool round trips (fake server), the projector's placement
accounting, the service's capability check, reference resolution and image token
budget, and the Python client's upload of in-process image parts.
"""

from __future__ import annotations

import base64
import json
import struct
import zlib
from dataclasses import replace
from pathlib import Path
from types import SimpleNamespace
from typing import Any, Iterator
from uuid import uuid4

import pytest

from orchestrator.catalog import Catalog
from orchestrator.hosts.text import ImageInputError, TextHost
from orchestrator.images import (IMAGE_BYTES_LIMIT, IMAGES_LIMIT, ImageError, estimate_tokens,
                                 inspect_image, openai_messages, tool_message)
from orchestrator.placement import TextPlacement
from orchestrator.service import ServiceConfig, _Artifact, _Job, _Runtime
from orchestrator.service_protocol import BatchSpec, JobSpec, ServiceError
from orchestrator.store import InstalledModel
from orchestrator.tools import ToolRegistry, ToolSpec
from service_fakes import context_window, facade, reasoning_allowance

QWEN4 = "qwen4-35b-a3b-ud-q4kxl"


def png(width: int = 8, height: int = 6) -> bytes:
    raw = b"".join(b"\x00" + b"\x10\x20\x30" * width for _ in range(height))

    def chunk(kind: bytes, data: bytes) -> bytes:
        return (struct.pack(">I", len(data)) + kind + data
                + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF))

    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height,
                                                             8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


def jpeg(width: int = 640, height: int = 480, *, frame: int = 0xC0) -> bytes:
    """A JPEG header skeleton: SOI, APP0, a frame header, a scan header, EOI."""
    app0 = b"\xff\xe0" + struct.pack(">H", 16) + b"JFIF\x00\x01\x01\x00\x00\x01\x00\x01\x00\x00"
    sof = (b"\xff" + bytes([frame]) + struct.pack(">HBHHB", 17, 8, height, width, 3)
           + b"\x01\x22\x00\x02\x11\x01\x03\x11\x01")
    sos = b"\xff\xda" + struct.pack(">H", 12) + b"\x03\x01\x00\x02\x11\x03\x11\x00\x3f\x00"
    return b"\xff\xd8" + app0 + sof + sos + b"\x12\x34" + b"\xff\xd9"


def part(data: bytes) -> dict[str, Any]:
    return {"type": "image", "data": data}


# -- validation ---------------------------------------------------------------


def test_png_and_jpeg_are_sniffed_with_their_size() -> None:
    image = inspect_image(png(8, 6))
    assert (image.media_type, image.width, image.height) == ("image/png", 8, 6)
    image = inspect_image(jpeg(640, 480))
    assert (image.media_type, image.width, image.height) == ("image/jpeg", 640, 480)
    assert inspect_image(jpeg(32, 16, frame=0xC2)).width == 32  # Progressive.
    assert image.data_uri().startswith("data:image/jpeg;base64,")
    assert image.openai_part()["image_url"]["url"] == image.data_uri()


@pytest.mark.parametrize("data", [
    b"", b"RIFF\x10\x00\x00\x00WEBPVP8 ", b"GIF89a....", b"<svg/>", "image",
    png()[:-5],                                     # Truncated PNG.
    png()[:30] + b"\x00" + png()[31:],              # Corrupt chunk/CRC.
    jpeg()[:-2],                                    # No EOI.
    jpeg(0, 10),                                    # Zero width.
    jpeg(9000, 10),                                 # Side above the limit.
    jpeg(5000, 5000),                               # Pixels above the limit.
    b"\xff\xd8\xff\xd9",                            # No frame header.
    jpeg(frame=0xC4),                               # DHT is not a frame.
])
def test_invalid_images_are_rejected(data: Any) -> None:
    with pytest.raises(ImageError):
        inspect_image(data)


def test_image_bytes_are_bounded() -> None:
    oversized = jpeg()[:-2] + b"\x00" * IMAGE_BYTES_LIMIT + b"\xff\xd9"
    with pytest.raises(ImageError, match="byte limit"):
        inspect_image(oversized)


# -- message and tool conversion ---------------------------------------------------


def test_messages_become_text_and_data_uri_parts() -> None:
    messages = [{"role": "system", "content": "Be brief."},
                {"role": "user", "content": [{"type": "text", "text": "What is this?"},
                                             part(png())]}]
    converted, images = openai_messages(messages)
    assert converted[0] == messages[0] and len(images) == 1
    text, image = converted[1]["content"]
    assert text == {"type": "text", "text": "What is this?"}
    url = image["image_url"]["url"]
    assert image["type"] == "image_url" and base64.b64decode(url.split(",", 1)[1]) == png()


@pytest.mark.parametrize("messages, message", [
    ([{"role": "system", "content": [part(png())]}], "only valid in user"),
    ([{"role": "user", "content": [{"type": "image_url", "image_url": {"url": "x"}}]}],
     "text or image"),
    ([{"role": "user", "content": [{"type": "image", "url": "https://example.com/a.png"}]}],
     "exactly type"),
    ([{"role": "user", "content": [part(png())] * (IMAGES_LIMIT + 1)}], "At most"),
    ([{"role": "user", "content": [part(b"not an image")]}], "PNG or JPEG"),
])
def test_bad_message_parts_are_rejected(messages: list, message: str) -> None:
    with pytest.raises(ImageError, match=message):
        openai_messages(messages)


def test_tool_results_without_images_stay_json() -> None:
    assert tool_message("c1", {"ok": True}, vision=True, budget=[8]) == {
        "role": "tool", "tool_call_id": "c1", "content": '{"ok": true}'}


def test_tool_images_become_parts_of_the_tool_message() -> None:
    budget = [2]
    message = tool_message("c1", {"ok": True, "images": [part(png())]}, vision=True,
                           budget=budget)
    text, image = message["content"]
    assert json.loads(text["text"]) == {"ok": True, "images": ["image 1 of 1 follows"]}
    assert image["image_url"]["url"].startswith("data:image/png;base64,")
    assert budget == [1]


@pytest.mark.parametrize("result, vision, budget, note", [
    ({"images": [part(png())]}, False, 8, "cannot see images"),
    ({"images": [part(png())] * 2}, True, 1, "at most"),
    ({"images": [part(b"junk")]}, True, 8, "PNG or JPEG"),
    ({"images": []}, True, 8, "non-empty list"),
    ({"images": "render.png"}, True, 8, "non-empty list"),
])
def test_unusable_tool_images_become_a_note(result: dict, vision: bool, budget: int,
                                            note: str) -> None:
    message = tool_message("c1", result, vision=vision, budget=[budget])
    assert note in json.loads(message["content"])["images"]


def test_token_estimate_never_undercounts_the_measured_qwen4_sizes() -> None:
    # (width, height) -> image tokens measured on Qwen4 with --image-max-tokens 2048.
    measured = {(32, 32): 11, (256, 256): 66, (512, 512): 258, (1024, 768): 770,
                (1280, 720): 882, (1920, 1080): 2042, (2048, 2048): 2027, (4096, 256): 1026}
    for (width, height), tokens in measured.items():
        image = SimpleNamespace(width=width, height=height)
        estimate = estimate_tokens(image, 32, 2048)  # type: ignore[arg-type]
        assert tokens <= estimate <= tokens * 1.1 + 16


# -- wire protocol --------------------------------------------------------------

TEXT = {"kind": "text", "priority": "interactive"}
ARTIFACT = str(uuid4())


def user(*parts: dict) -> dict:
    return {"role": "user", "content": list(parts)}


def test_wire_image_parts_parse() -> None:
    job = str(uuid4())
    spec = JobSpec.parse({**TEXT, "messages": [
        user({"type": "text", "text": "Compare:"}, {"type": "image", "artifact_id": ARTIFACT},
             {"type": "image", "job": job})]})
    assert [p.get("artifact_id") or p.get("job") for p in spec.image_parts()] == [ARTIFACT, job]
    assert spec.image_jobs == (job,)


@pytest.mark.parametrize("content", [
    [{"type": "image", "data": "aGVsbG8="}],                       # No inline data.
    [{"type": "image", "url": "https://example.com/a.png"}],         # No URLs.
    [{"type": "image_url", "image_url": {"url": "data:image/png;base64,AA=="}}],
    [{"type": "image", "artifact_id": ARTIFACT.upper()}],           # Canonical UUIDs only.
    [{"type": "image", "artifact_id": ARTIFACT, "job": ARTIFACT}],
    [{"type": "image", "job": "earlier-ref"}],                      # Refs only inside batches.
    [{"type": "text", "text": "x", "extra": 1}],
    [],
    [{"type": "image", "artifact_id": ARTIFACT}] * (IMAGES_LIMIT + 1),
])
def test_bad_wire_parts_are_rejected(content: list) -> None:
    with pytest.raises(ServiceError) as caught:
        JobSpec.parse({**TEXT, "messages": [{"role": "user", "content": content}]})
    assert caught.value.code == "INVALID_SPEC"


def test_images_only_in_user_messages_and_text_jobs() -> None:
    image = {"type": "image", "artifact_id": ARTIFACT}
    with pytest.raises(ServiceError):
        JobSpec.parse({**TEXT, "messages": [{"role": "assistant", "content": [image]}]})
    with pytest.raises(ServiceError):
        JobSpec.parse({"kind": "tts", "priority": "interactive", "text": "Hi.",
                       "messages": [user(image)]})


def test_batch_image_refs_must_name_earlier_jobs() -> None:
    image_job = {"kind": "image", "priority": "blocking", "seed": 1, "text": "a red cube",
                 "ref": "render"}
    look = {**TEXT, "ref": "look", "messages": [user({"type": "image", "job": "render"})]}
    batch = BatchSpec.parse({"jobs": [image_job, look]})
    assert batch.jobs[1].image_jobs == ("render",)
    with pytest.raises(ServiceError):
        BatchSpec.parse({"jobs": [look, image_job]})


# -- TextHost ---------------------------------------------------------------------


def host_for(model_id: str, tmp_path: Path) -> TextHost:
    host = TextHost(base_url="http://127.0.0.1:9")  # External: no process, no restarts.
    host._model = InstalledModel(Catalog.default().get(model_id), tmp_path)
    return host


def test_vision_host_sends_image_parts(tmp_path: Path) -> None:
    host = host_for(QWEN4, tmp_path)
    sent: list[dict] = []
    host._post = lambda path, payload: sent.append(payload) or {  # type: ignore[method-assign]
        "choices": [{"message": {"content": "a red square"}}]}
    assert host.vision
    answer = host.chat([user({"type": "text", "text": "What is it?"}, part(png()))])
    assert answer == "a red square"
    content = sent[0]["messages"][0]["content"]
    assert content[1]["image_url"]["url"].startswith("data:image/png;base64,")


def test_text_only_host_rejects_images(tmp_path: Path) -> None:
    host = host_for("granite-4.2-8b-q4km", tmp_path)
    host._post = lambda *args: pytest.fail("no request")  # type: ignore[method-assign]
    assert not host.vision
    with pytest.raises(ImageInputError) as caught:
        host.chat([user(part(png()))])
    assert caught.value.vision is False
    with pytest.raises(ImageInputError):
        host.image_tokens([inspect_image(png())])


def test_image_tokens_use_the_catalog_vision_params(tmp_path: Path) -> None:
    host = host_for(QWEN4, tmp_path)
    assert host.image_tokens([inspect_image(png(1024, 768))]) == 32 * 24 + 16
    assert host.image_tokens([]) == 0


def render_registry() -> ToolRegistry:
    tool = SimpleNamespace(
        spec=ToolSpec("render_scene", "Render the scene to a PNG.",
                      {"type": "object", "properties": {}}),
        invoke=lambda arguments: {"ok": True, "images": [part(png(16, 16))]})
    return ToolRegistry([tool])


TOOL_CALL = {"id": "call-1", "type": "function",
             "function": {"name": "render_scene", "arguments": "{}"}}


def test_tool_returned_image_round_trip(tmp_path: Path) -> None:
    host = host_for(QWEN4, tmp_path)
    sent: list[dict] = []
    replies = iter([
        {"choices": [{"message": {"role": "assistant", "content": "",
                                  "tool_calls": [TOOL_CALL]}}]},
        {"choices": [{"message": {"content": "A green cube."}}]},
    ])
    host._post = lambda path, payload: sent.append(json.loads(json.dumps(payload))) or next(
        replies)  # type: ignore[method-assign]
    text, calls = host.chat_with_tools([user({"type": "text", "text": "Render it."})],
                                       render_registry())
    assert text == "A green cube." and calls[0].name == "render_scene"
    tool = sent[1]["messages"][-1]
    assert tool["role"] == "tool" and tool["tool_call_id"] == "call-1"
    assert json.loads(tool["content"][0]["text"]) == {"ok": True,
                                                      "images": ["image 1 of 1 follows"]}
    assert tool["content"][1]["image_url"]["url"].startswith("data:image/png;base64,")


def test_streamed_tool_image_round_trip(tmp_path: Path) -> None:
    host = host_for(QWEN4, tmp_path)
    sent: list[dict] = []
    rounds = iter([
        [{"choices": [{"delta": {"tool_calls": [{"index": 0, **TOOL_CALL}]}}]}],
        [{"choices": [{"delta": {"content": "A green cube."}}]}],
    ])

    def chunks(payload: dict) -> Iterator[dict]:
        sent.append(payload)
        yield from next(rounds)

    host._sse_chunks = chunks  # type: ignore[method-assign]
    text, _ = host.stream_chat_with_tools([user({"type": "text", "text": "Render."})],
                                          render_registry())
    assert text == "A green cube."
    assert sent[1]["messages"][-1]["content"][1]["type"] == "image_url"


def test_tool_images_reach_a_text_only_model_as_a_note(tmp_path: Path) -> None:
    host = host_for("granite-4.2-8b-q4km", tmp_path)
    sent: list[dict] = []
    replies = iter([
        {"choices": [{"message": {"role": "assistant", "tool_calls": [TOOL_CALL]}}]},
        {"choices": [{"message": {"content": "I cannot see it."}}]},
    ])
    host._post = lambda path, payload: sent.append(payload) or next(  # type: ignore[method-assign]
        replies)
    host.chat_with_tools([user({"type": "text", "text": "Render it."})], render_registry())
    assert "cannot see images" in json.loads(sent[1]["messages"][-1]["content"])["images"]


# -- projector placement -------------------------------------------------------


def test_projector_vram_is_part_of_the_split() -> None:
    placement = Catalog.default().get(QWEN4).placement
    assert placement is not None and placement.vision_vram_gib == 1.25
    without = replace(placement, vision_vram_gib=0.0)
    assert placement.full_vram_gib == pytest.approx(without.full_vram_gib + 1.25)
    # The L4 budget of exp. 0116 (15.88 GiB): two more expert layers move to RAM.
    plan, before = placement.plan(15.884), without.plan(15.884)
    assert (before.cpu_moe_layers, plan.cpu_moe_layers) == (18, 20)
    assert plan.vram_gib <= 15.884 and plan.vram_gib == pytest.approx(15.728, abs=0.01)
    assert TextPlacement.from_dict(placement.to_dict()) == placement
    assert "vision_vram_gib" not in without.to_dict()


def test_catalog_full_gpu_vram_includes_the_projector() -> None:
    model = Catalog.default().get(QWEN4)
    assert model.vram_gb == pytest.approx(model.placement.full_vram_gib, abs=0.05)


# -- service ---------------------------------------------------------------------


def runtime(*, vision: bool, host: Any = None) -> _Runtime:
    service = _Runtime(ServiceConfig(), None, None)
    service.state = "ready"
    states = {name: {"state": "ready", "loaded": False, "warm": False}
              for name in ("agentic", "tts", "stt", "image", "image_to_3d", "animation")}
    states["agentic"]["vision"] = vision
    service.facade = facade(capabilities=lambda: {"capabilities": states, "provisioning": {}},
                            **({"text": host} if host is not None else {}))
    return service


def dispose(service: _Runtime) -> None:
    for executor in service.executors.values():
        executor.shutdown(wait=True)


def upload(service: _Runtime, data: bytes, media_type: str = "image/png") -> str:
    return service.publish_visual(data, media_type)["artifact_id"]


def test_capabilities_expose_vision_on_the_text_kind() -> None:
    service = runtime(vision=True)
    try:
        assert service.capabilities()["kinds"]["text"]["vision"] is True
    finally:
        dispose(service)


def test_capabilities_report_a_loaded_visual_worker() -> None:
    """A resident image worker the facade reports loaded is loaded (and warm) on the wire."""
    service = runtime(vision=True)
    states = service.facade.capabilities()["capabilities"]
    states["image"] = {"state": "ready", "loaded": True}  # As the facade reports it.
    try:
        kinds = service.capabilities()["kinds"]
        assert (kinds["image"]["loaded"], kinds["image"]["warm"]) == (True, True)
        assert kinds["image_to_3d"]["subjects"]["living"]["loaded"] is False
        assert kinds["image_to_3d"]["subjects"]["object"]["loaded"] is False
    finally:
        dispose(service)


def test_images_for_a_model_without_vision_fail_early() -> None:
    service = runtime(vision=False)
    try:
        artifact = upload(service, png())
        with pytest.raises(ServiceError) as caught:
            service.submit(JobSpec.parse({**TEXT, "messages": [
                user({"type": "image", "artifact_id": artifact})]}))
        assert caught.value.code == "VISION_UNSUPPORTED"
    finally:
        dispose(service)


def test_jpeg_uploads_are_validated() -> None:
    service = runtime(vision=True)
    try:
        assert service.publish_visual(jpeg(), "image/jpeg")["media_type"] == "image/jpeg"
        for data in (png(), b"\xff\xd8\xff junk"):
            with pytest.raises(ServiceError):
                service.publish_visual(data, "image/jpeg")
    finally:
        dispose(service)


def test_artifact_images_are_copied_and_resolved_for_the_host() -> None:
    service = runtime(vision=True)
    try:
        artifact = upload(service, png(1024, 768))
        spec = JobSpec.parse({**TEXT, "messages": [
            user({"type": "text", "text": "Describe."},
                 {"type": "image", "artifact_id": artifact})]})
        job = service._prepare(spec, "fp", {}, None)
        del service.artifacts[artifact]  # The job owns a copy.
        messages, images = service._host_messages(job)
        assert messages[0]["content"][1] == {"type": "image", "data": png(1024, 768)}
        assert (images[0].width, images[0].height) == (1024, 768)
        glb = str(uuid4())
        service.artifacts[glb] = _Artifact(b"glTF", 0, media_type="model/gltf-binary")
        with pytest.raises(ServiceError) as caught:
            service._prepare(JobSpec.parse({**TEXT, "messages": [
                user({"type": "image", "artifact_id": glb})]}), "fp", {}, None)
        assert caught.value.code == "INVALID_IMAGE"
        with pytest.raises(ServiceError) as caught:
            service._prepare(JobSpec.parse({**TEXT, "messages": [
                user({"type": "image", "artifact_id": str(uuid4())})]}), "fp", {}, None)
        assert caught.value.code == "ARTIFACT_NOT_FOUND"
    finally:
        dispose(service)


def test_image_job_output_is_an_implicit_dependency_delivered_on_success() -> None:
    service = runtime(vision=True)
    try:
        source = _Job(str(uuid4()), JobSpec.parse({"kind": "image", "priority": "blocking",
                                                   "seed": 1, "text": "a cube"}), "fp")
        service.jobs[source.id] = source
        job = service._prepare(JobSpec.parse({**TEXT, "messages": [
            user({"type": "image", "job": source.id})]}), "fp", {}, None)
        assert source.id in job.depends_on and job.input_images == [None]
        service.jobs[job.id] = job
        source.state = "succeeded"
        source.result = {"artifact_id": upload(service, png())}
        service._deliver(source)
        assert job.input_images == [png()]
        wrong = _Job(str(uuid4()), JobSpec.parse({**TEXT, "text": "hi"}), "fp")
        service.jobs[wrong.id] = wrong
        with pytest.raises(ServiceError) as caught:
            service._prepare(JobSpec.parse({**TEXT, "messages": [
                user({"type": "image", "job": wrong.id})]}), "fp", {}, None)
        assert caught.value.code == "INVALID_SPEC"
    finally:
        dispose(service)


def budget_host(tokens: int, seen: list) -> SimpleNamespace:
    def chat(messages: list, registry: Any, **kwargs: Any) -> tuple:
        seen.append(messages)
        return "a red square", []

    return SimpleNamespace(
        context_window=context_window, reasoning_allowance=reasoning_allowance,
        stream_chat_with_tools=chat,
        _post=lambda path, payload: seen.append(payload) or {"tokens": [0] * tokens},
        image_tokens=lambda images: sum(1000 for _ in images))


@pytest.mark.parametrize("tokens, fits", [(4096 - 512 - 256 - 1000, True),
                                          (4096 - 512 - 256 - 999, False)])
def test_budget_counts_image_tokens(tokens: int, fits: bool) -> None:
    seen: list = []
    service = runtime(vision=True, host=budget_host(tokens, seen))
    try:
        artifact = upload(service, png())
        job = service._prepare(JobSpec.parse({**TEXT, "messages": [
            user({"type": "text", "text": "What?"},
                 {"type": "image", "artifact_id": artifact})]}), "fp", {}, None)
        if not fits:
            with pytest.raises(ServiceError) as caught:
                service._infer(job)
            assert caught.value.code == "CONTEXT_LIMIT"
            return
        assert service._infer(job)["text"] == "a red square"
        tokenized = seen[0]["content"]
        assert "<image>" in tokenized and "base64" not in tokenized
        assert seen[1][0]["content"][1] == {"type": "image", "data": png()}
    finally:
        dispose(service)


def test_tool_result_artifacts_are_resolved_and_consumed() -> None:
    service = runtime(vision=True)
    try:
        artifact = upload(service, png())
        resolved = service._tool_result_images(
            {"ok": True, "images": [{"type": "image", "artifact_id": artifact}]})
        assert resolved == {"ok": True, "images": [part(png())]}
        assert artifact not in service.artifacts and service.artifact_bytes == 0
        missing = service._tool_result_images(
            {"images": [{"type": "image", "artifact_id": artifact}]})
        assert "omitted" in missing["images"]
        assert service._tool_result_images({"ok": True}) == {"ok": True}
    finally:
        dispose(service)


# -- Python client --------------------------------------------------------------


def test_client_uploads_in_process_image_parts_and_releases_them() -> None:
    from orchestrator.client import ServiceClient

    client = ServiceClient.__new__(ServiceClient)
    requests: list[tuple] = []

    def request(method: str, path: str, **kwargs: Any) -> dict:
        requests.append((method, path, kwargs.get("headers"), kwargs.get("payload")))
        if method == "POST" and path == "/v1/artifacts":
            return {"artifact_id": "00000000-0000-4000-8000-000000000001"}
        return {}

    client._request = request  # type: ignore[method-assign]
    client._submit_wire = lambda spec, deadline=None: requests.append(  # type: ignore
        ("SUBMIT", spec)) or {"job_id": "x"}
    client._submit({**TEXT, "messages": [user({"type": "text", "text": "Hi"},
                                              part(jpeg()))]}, deadline=None)
    assert requests[0][:3] == ("POST", "/v1/artifacts", {"Content-Type": "image/jpeg"})
    assert requests[1][1]["messages"][0]["content"][1] == {
        "type": "image", "artifact_id": "00000000-0000-4000-8000-000000000001"}
    assert requests[2][:2] == ("DELETE", "/v1/artifacts/00000000-0000-4000-8000-000000000001")
