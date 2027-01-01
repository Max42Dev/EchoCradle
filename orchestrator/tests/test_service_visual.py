"""Offline visual service contracts: fake facade, real containers, no GPU/downloads."""

from __future__ import annotations

import asyncio
import hashlib
import json
import struct
import threading
import time
import zlib
from contextlib import contextmanager
from pathlib import Path
from types import SimpleNamespace
from uuid import uuid4

import httpx
import pytest

from orchestrator.service import ServiceConfig, _Runtime, create_app
from orchestrator.service_protocol import (
    ARTIFACT_LIMIT, PCM_LIMIT, VISUAL_LIMIT, JobSpec, ServiceError, TTL_SECONDS,
)
from service_fakes import facade as snapshot_facade


def png() -> bytes:
    def chunk(kind: bytes, data: bytes) -> bytes:
        return (struct.pack(">I", len(data)) + kind + data
                + struct.pack(">I", zlib.crc32(kind + data)))

    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", struct.pack(">IIBBBBB", 1, 1, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(b"\x00\xff\x00\x00\xff"))
            + chunk(b"IEND", b""))


def glb() -> bytes:
    document = json.dumps({"asset": {"version": "2.0"}, "scene": 0,
                           "scenes": [{"nodes": []}]}).encode()
    document += b" " * (-len(document) % 4)
    return (struct.pack("<4sII", b"glTF", 2, 20 + len(document))
            + struct.pack("<I4s", len(document), b"JSON") + document)


class FakeFacade:
    def __init__(self) -> None:
        snapshot = snapshot_facade()
        self.__dict__.update(vars(snapshot))
        self.visual = SimpleNamespace(availability=lambda: {
            kind: {"available": True, "reasons": []}
            for kind in ("image", "object_3d", "image_to_3d", "animate_3d")
        })
        self.text = SimpleNamespace(loaded_model_id="offline")
        self.calls: list[tuple] = []
        self.subjects: list[str] = []
        self.paths: list[Path] = []
        self.bad_output = False
        self.entered = threading.Event()
        self.release = threading.Event()
        self.block = False
        self.load_seconds = 0.0

    def generate_image(
        self, text: str, output: Path, *, seed: int, negative_prompt: str,
        pose: str | None, frame: str | None, should_stop: object, ticket: object = None,
    ) -> None:
        self.calls.append(("image", text, seed, negative_prompt, *filter(None, (pose, frame))))
        self.paths.append(output)
        time.sleep(self.load_seconds)  # A cold model load: not run time.
        if getattr(ticket, "on_loaded", None) is not None:
            ticket.on_loaded()
        self.entered.set()
        if self.block:
            self.release.wait(3)
        output.write_bytes(b"invalid" if self.bad_output else png())

    def generate_3d(
        self, source: Path, output: Path, *, seed: int, subject: str, should_stop: object,
        ticket: object = None,
    ) -> None:
        self.subjects.append(subject)
        self.calls.append(("image_to_3d", source.read_bytes(), seed))
        self.paths.extend([source, output])
        output.write_bytes(glb())

    def animate_3d(
        self, source: Path, output: Path, *, seed: int, should_stop: object,
        ticket: object = None,
    ) -> None:
        self.calls.append(("animate_3d", source.read_bytes(), seed))
        self.paths.extend([source, output])
        output.write_bytes(glb())

    @contextmanager
    def request(self, capability: str):
        self.calls.append(("reload", "selected-text"))
        yield self.text


def runtime() -> _Runtime:
    service = _Runtime(ServiceConfig(), None, None)
    service.state = "ready"
    service.facade = FakeFacade()
    del service.facade.request
    return service


async def finish(service: _Runtime) -> None:
    if service.scheduler is not None:
        service.scheduler.stop()
    for executor in service.executors.values():
        executor.shutdown(wait=True)


@pytest.mark.parametrize("changes", [
    {"seed": True}, {"seed": -1}, {"seed": 2**32}, {"seed": 1.0},
    {"deadline_ms": 999}, {"deadline_ms": 3_600_001}, {"deadline_ms": True},
    {"session_id": None}, {"streaming": False}, {"turn_id": str(uuid4())},
    {"messages": []}, {"max_tokens": 1}, {"temperature": 1}, {"json_schema": {}},
    {"input_artifact_id": str(uuid4())}, {"negative_prompt": None},
    {"idempotency_key": None}, {"text": ""}, {"pose": None}, {"pose": "lying"},
    {"frame": None}, {"frame": "window"}, {"frame": "panel", "pose": "standing"},
])
def test_strict_visual_fields(changes: dict) -> None:
    with pytest.raises(ServiceError):
        JobSpec.parse({"kind": "image", "priority": "interactive", "text": "portrait", "seed": 0, **changes})


@pytest.mark.parametrize("kind", ["image", "image_to_3d", "animate_3d"])
def test_visual_required_fields_and_limits(kind: str) -> None:
    data = {"kind": kind, "priority": "blocking", "seed": 2**32 - 1}
    data.update({"text": "portrait"} if kind == "image" else
                {"input_artifact_id": str(uuid4())})
    if kind == "image_to_3d":
        data["subject"] = "object"
    assert JobSpec.parse(data).deadline_ms == 600_000
    assert JobSpec.parse({**data, "deadline_ms": 3_600_000}).seed == 2**32 - 1
    for key in ("seed", "text" if kind == "image" else "input_artifact_id"):
        with pytest.raises(ServiceError):
            JobSpec.parse({k: v for k, v in data.items() if k != key})
    if kind != "image":
        for extra in ({"text": "no"}, {"negative_prompt": "no"}, {"pose": "standing"},
                      {"frame": "panel"}):
            with pytest.raises(ServiceError):
                JobSpec.parse({**data, **extra})


@pytest.mark.parametrize("kind", ["text", "tts", "stt"])
def test_visual_fields_do_not_relax_existing_parser(kind: str) -> None:
    data = {"kind": kind, "priority": "interactive", "text": "hello"} if kind != "stt" else {
        "kind": kind, "priority": "interactive", "input_artifact_id": str(uuid4()),
    }
    for extra in ({"seed": 1}, {"negative_prompt": ""}, {"pose": "standing"}, {"frame": "panel"}):
        with pytest.raises(ServiceError):
            JobSpec.parse({**data, **extra})


def test_chaining_reuse_idempotency_integrity_and_deleted_input() -> None:
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.start_scheduler()
        try:
            spec = JobSpec.parse({"kind": "image", "priority": "interactive", "text": "portrait", "seed": 7,
                                  "negative_prompt": "blur", "pose": "standing",
                                  "idempotency_key": "first"})
            first = service.submit(spec)
            assert service.submit(spec) is first
            await service.idle(2)
            assert first.state == "succeeded" and first.result["seed"] == 7
            assert first.result["experimental"] is True
            assert first.result["byte_length"] == len(png())
            assert first.result["sha256"] == hashlib.sha256(png()).hexdigest()
            image_id = first.result["artifact_id"]
            second = service.submit(JobSpec.parse({
                "kind": "image_to_3d", "subject": "living", "priority": "interactive",
                "input_artifact_id": image_id, "seed": 8,
            }))
            reused = service.submit(second.spec)
            assert image_id in service.artifacts
            assert second.input_visual == png()
            assert second.input_visual is not service.artifacts[image_id].pcm
            removed = service.artifacts.pop(image_id)
            service.artifact_bytes -= len(removed.pcm)
            await service.idle(2)
            assert second.state == reused.state == "succeeded"
            mesh_id = second.result["artifact_id"]
            final = service.submit(JobSpec.parse({
                "kind": "animate_3d", "priority": "interactive", "input_artifact_id": mesh_id, "seed": 9,
            }))
            await service.idle(2)
            assert final.state == "succeeded"
            assert final.result["media_type"] == "model/gltf-binary"
            assert mesh_id in service.artifacts
            assert second.input_visual is None and final.input_visual is None
            assert [call[0] for call in service.facade.calls] == [
                "image", "image_to_3d", "image_to_3d", "animate_3d",
            ]
            assert not any(path.exists() for path in service.facade.paths)
            with pytest.raises(ServiceError) as caught:
                service.submit(JobSpec.parse({"kind": "image", "priority": "interactive", "text": "different", "seed": 7,
                                               "idempotency_key": "first"}))
            assert caught.value.code == "IDEMPOTENCY_CONFLICT"
        finally:
            await finish(service)

    asyncio.run(run())


def test_unavailable_and_shippable_are_independent_of_text_startup() -> None:
    service = runtime()
    try:
        service.facade.capabilities = lambda: {"capabilities": {
            "agentic": {"state": "ready"}, "image": {"state": "unsupported"},
        }}
        assert service.capabilities()["kinds"]["text"]["state"] == "ready"
        assert service.capabilities()["kinds"]["image"]["state"] == "unsupported"
        with pytest.raises(ServiceError) as caught:
            service.submit(JobSpec.parse({"kind": "image", "priority": "interactive", "text": "x", "seed": 0}))
        assert caught.value.code == "UNSUPPORTED_KIND"
    finally:
        for executor in service.executors.values():
            executor.shutdown(wait=True)


@pytest.mark.parametrize("deadline", [False, True])
def test_cancelled_native_completion_never_publishes(deadline: bool) -> None:
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        facade = service.facade
        facade.block = True
        job = service.submit(JobSpec.parse({"kind": "image", "priority": "interactive", "text": "x", "seed": 1}))
        service.start_scheduler()
        try:
            assert await asyncio.to_thread(facade.entered.wait, 1)
            service.cancel_job(job, deadline=deadline)
            assert job.host_pending
            job.completed = time.monotonic() - TTL_SECONDS - 1
            service.prune()
            assert job.id in service.jobs
            facade.release.set()
            await service.idle(2)
            assert not service.artifacts and not job.host_pending and job.result is None
            assert job.state == ("failed" if deadline else "cancelled")
            assert not any(path.exists() for path in facade.paths)
        finally:
            facade.release.set()
            await finish(service)

    asyncio.run(run())


def test_bad_output_and_wrong_input_mime() -> None:
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.facade.bad_output = True
        pcm = service.publish(b"\0\0", 16000)
        try:
            with pytest.raises(ServiceError, match="media type"):
                service.submit(JobSpec.parse({"kind": "image_to_3d", "subject": "living",
                                              "priority": "interactive", "seed": 1,
                                               "input_artifact_id": pcm["artifact_id"]}))
            assert pcm["artifact_id"] in service.artifacts
            job = service.submit(JobSpec.parse({"kind": "image", "priority": "interactive", "text": "x", "seed": 1}))
            service.start_scheduler()
            await service.idle(2)
            assert job.state == "failed" and job.error["code"] == "INVALID_OUTPUT"
            assert len(service.artifacts) == 1
            assert not any(path.exists() for path in service.facade.paths)
        finally:
            await finish(service)

    asyncio.run(run())


def test_input_copies_share_aggregate_quota_and_queued_cancel_releases() -> None:
    service = runtime()
    try:
        artifact = service.publish_visual(png(), "image/png")
        spec = JobSpec.parse({"kind": "image_to_3d", "subject": "living",
                              "priority": "interactive", "seed": 1,
                              "input_artifact_id": artifact["artifact_id"]})
        job = service.submit(spec)
        service.artifact_bytes = ARTIFACT_LIMIT - len(png())
        with pytest.raises(ServiceError) as caught:
            service.submit(spec)
        assert caught.value.code == "RESOURCE_EXHAUSTED"
        service.cancel_job(job)
        assert job.input_visual is None and not service.scheduler.snapshot()["queued"]
        assert service.submit(spec).input_visual == png()
    finally:
        for executor in service.executors.values():
            executor.shutdown(wait=True)


def test_completed_visual_input_is_released_before_publication() -> None:
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        # Valid GLBs with padded JSON exercise the real aggregate byte quota.
        def sized_glb(size: int) -> bytes:
            document = glb()[20:].ljust(size - 20, b" ")
            return (struct.pack("<4sII", b"glTF", 2, size)
                    + struct.pack("<I4s", len(document), b"JSON") + document)

        source = sized_glb(24 * 1024 * 1024)
        output = sized_glb(20 * 1024 * 1024)
        artifact = service.publish_visual(source, "model/gltf-binary")
        job = service.submit(JobSpec.parse({
            "kind": "animate_3d", "priority": "interactive", "seed": 1, "input_artifact_id": artifact["artifact_id"],
        }))
        assert service.artifact_bytes + len(job.input_visual) + len(output) > ARTIFACT_LIMIT

        def infer(current: object, ticket: object) -> tuple[bytes, str]:
            assert current.host_pending and current.input_visual == source
            return output, "model/gltf-binary"

        service.infer = infer
        service.start_scheduler()
        try:
            await service.idle(3)
            assert job.state == "succeeded", job.error
            assert job.input_visual is None and not job.host_pending
            assert artifact["artifact_id"] in service.artifacts
            assert service.artifact_bytes == len(source) + len(output)
            assert service.artifacts[job.result["artifact_id"]].pcm == output
        finally:
            await finish(service)

    asyncio.run(run())


def test_artifact_routes_preserve_pcm_and_validate_visuals() -> None:
    async def run() -> None:
        app = create_app(ServiceConfig(port=8765), token="offline")
        service = app.state.service
        service.state = "ready"
        try:
            async with httpx.AsyncClient(
                transport=httpx.ASGITransport(app=app), base_url="http://127.0.0.1:8765",
                headers={"Authorization": "Bearer offline"},
            ) as client:
                for media_type, data in [("image/png", png()), ("model/gltf-binary", glb())]:
                    response = await client.post("/v1/artifacts", content=data,
                                                 headers={"Content-Type": media_type})
                    assert response.status_code == 201, response.text
                    result = response.json()
                    downloaded = await client.get(f"/v1/artifacts/{result['artifact_id']}")
                    assert downloaded.content == data
                    assert downloaded.headers["content-type"] == media_type
                    assert downloaded.headers["x-content-sha256"] == result["sha256"]
                    assert "x-sample-rate" not in downloaded.headers
                    malformed = await client.post("/v1/artifacts", content=b"invalid",
                                                  headers={"Content-Type": media_type})
                    assert malformed.status_code == 422
                    excessive = await client.post("/v1/artifacts", content=b"",
                        headers={"Content-Type": media_type,
                                 "Content-Length": str(VISUAL_LIMIT + 1)})
                    assert excessive.status_code == 413
                response = await client.post("/v1/artifacts", content=b"\0\0", headers={
                    "Content-Type": "application/octet-stream", "X-Sample-Rate": "16000",
                })
                assert set(response.json()) == {"artifact_id"}
                downloaded = await client.get(f"/v1/artifacts/{response.json()['artifact_id']}")
                assert downloaded.headers["x-sample-rate"] == "16000"
                assert downloaded.headers["x-sample-count"] == "1"
                assert downloaded.content == b"\0\0"
                too_big = await client.post("/v1/artifacts", content=b"", headers={
                    "Content-Type": "application/octet-stream",
                    "Content-Length": str(PCM_LIMIT + 1),
                })
                assert too_big.status_code == 413
        finally:
            await finish(service)

    asyncio.run(run())


def test_text_runs_beside_a_running_visual_job_when_admission_fits() -> None:
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.diagnostics["actual"]["text"] = {"model_id": "selected-text"}
        service.facade.block = True
        image = service.submit(JobSpec.parse({"kind": "image", "priority": "background",
                                              "text": "x", "seed": 1}))
        service.start_scheduler()

        def infer(job: object) -> object:
            service.facade.calls.append(("text",))
            return {"text": "ok", "calls": []}

        service._infer = infer
        try:
            assert await asyncio.to_thread(service.facade.entered.wait, 1)
            # Different roles have their own executors: the interactive chat does not
            # wait for the long visual job when admission says both fit.
            text = service.submit(JobSpec.parse({"kind": "text", "priority": "interactive",
                                                 "text": "hello"}))
            while text.state != "succeeded":
                await asyncio.sleep(0.01)
            assert image.state == "running"
            service.facade.release.set()
            await service.idle(2)
            assert image.state == text.state == "succeeded"
            assert [call[0] for call in service.facade.calls] == ["image", "text"]
        finally:
            service.facade.release.set()
            await finish(service)

    asyncio.run(run())


def test_preempted_model_load_requeues_the_background_job() -> None:
    from orchestrator.admission import AdmissionError

    class PreemptibleTicket:
        def __init__(self, role: str) -> None:
            self.role, self.evicted, self.released = role, (), False
            self.loading = threading.Event()
            self.preempted = threading.Event()
            self.should_stop = None

        def release(self) -> None:
            self.released = True

        def preempt(self) -> bool:
            if not self.loading.is_set():
                return False
            self.preempted.set()
            return True

    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        tickets: list[PreemptibleTicket] = []

        def admit(capability, reserve=(), protected=(), keep=()):
            tickets.append(PreemptibleTicket(capability))
            return tickets[-1]

        def generate_image(text, output, *, seed, negative_prompt, pose, frame, should_stop, ticket=None):
            service.facade.calls.append(("image", seed))
            if len(tickets) == 1:  # the first attempt is still loading its worker
                ticket.loading.set()
                assert ticket.preempted.wait(3)
                raise AdmissionError("image", code="PREEMPTED", resource="load")
            output.write_bytes(png())

        service.facade.admit = admit
        service.facade.generate_image = generate_image
        job = service.submit(JobSpec.parse({"kind": "image", "priority": "background",
                                            "text": "x", "seed": 7}))
        service.start_scheduler()
        try:
            while not tickets or not tickets[0].loading.is_set():
                await asyncio.sleep(0.01)
            assert job.state == "running" and job.ticket is tickets[0]
            assert service._preempt(SimpleNamespace(key=job.id)) is True
            await service.idle(3)
            assert job.state == "succeeded" and job.error is None
            assert service.facade.calls == [("image", 7), ("image", 7)]
            assert service.scheduler.requeued == [job.id]
            assert job.ticket is None and all(t.released for t in tickets)
            # Once loaded (or finished), a job can no longer be preempted.
            assert service._preempt(SimpleNamespace(key=job.id)) is False
        finally:
            await finish(service)

    asyncio.run(run())


def test_backend_availability_diagnostics_and_exceptions() -> None:
    service = runtime()
    try:
        service.facade.capabilities = lambda: {"capabilities": {
            "agentic": {"state": "ready"},
            "image": {"state": "queued"},
            "image_to_3d": {"state": "failed", "error": {"code": "INSUFFICIENT_DISK_SPACE"}},
        }}
        kinds = service.capabilities()["kinds"]
        assert kinds["image"]["state"] == "queued"
        living = kinds["image_to_3d"]["subjects"]["living"]
        assert living["state"] == "failed"
        assert living["error"]["code"] == "INSUFFICIENT_DISK_SPACE"
        assert kinds["image_to_3d"]["subjects"]["object"]["state"] == "unsupported"
        assert kinds["animate_3d"]["state"] == "unsupported"
        assert kinds["text"]["state"] == "ready"
    finally:
        for executor in service.executors.values():
            executor.shutdown(wait=True)


def test_startup_inspection_is_off_loop_and_requests_use_cached_checks(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    async def run() -> None:
        service = runtime()
        service.state = "starting"
        entered = threading.Event()
        release = threading.Event()
        inspections: list[int] = []
        loop_thread = threading.get_ident()

        def inspect_deployment() -> dict:
            inspections.append(threading.get_ident())
            entered.set()
            assert release.wait(3), "Event loop stalled during visual inspection"
            return service.diagnostics

        monkeypatch.setattr(service, "_load_profile", inspect_deployment)
        try:
            await service.start()
            assert await asyncio.to_thread(entered.wait, 1)
            # The loop remains available while the native inspection is blocked.
            assert service.state == "starting"
            assert service.capabilities()["kinds"]["image"]["state"] == "queued"
            release.set()
            await asyncio.wait_for(service.startup_task, 2)
            assert len(inspections) == 1 and inspections[0] != loop_thread
            assert service.state == "ready"

            def unexpected_check() -> dict:
                pytest.fail("Request path repeated deployment inspection")

            service.facade.visual.availability = unexpected_check
            for _ in range(3):
                kinds = service.capabilities()["kinds"]
                assert kinds["image"]["state"] == "ready"
                for subject in ("object", "living"):
                    assert kinds["image_to_3d"]["subjects"][subject]["state"] == "ready"
                assert kinds["animate_3d"]["state"] == "ready"
                service.submit(JobSpec.parse({"kind": "image", "priority": "interactive", "text": "x", "seed": 1}))
            await service.idle(2)
            assert all(job.state == "succeeded" for job in service.jobs.values())
            assert len(inspections) == 1
        finally:
            release.set()
            if service.startup_task:
                await service.startup_task
            if service.housekeeping:
                service.housekeeping.cancel()
                await asyncio.gather(service.housekeeping, return_exceptions=True)
            await finish(service)

    asyncio.run(run())


@pytest.mark.parametrize("state", ["queued", "downloading", "installing", "failed"])
def test_selected_uninstalled_visual_is_admitted(state: str) -> None:
    service = runtime()
    service.facade.capabilities = lambda: {"capabilities": {"image": {"state": state}}}
    try:
        assert service.visual_availability()["image"]["state"] == state
        job = service.submit(JobSpec.parse({"kind": "image", "priority": "interactive", "text": "x", "seed": 1}))
        assert job.state == "queued"
    finally:
        for executor in service.executors.values():
            executor.shutdown(wait=True)


@pytest.mark.parametrize("kind", ["animate_3d", "stt"])
@pytest.mark.parametrize("deadline", [False, True])
def test_cancelled_native_keeps_input_until_return(kind: str, deadline: bool) -> None:
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        entered = threading.Event()
        release = threading.Event()
        visual = kind == "animate_3d"
        data = glb() if visual else b"\0\0"
        artifact = (service.publish_visual(data, "model/gltf-binary") if visual else
                    service.publish(data, 16000))
        spec = {"kind": kind, "priority": "blocking", "input_artifact_id": artifact["artifact_id"]}
        if visual:
            spec["seed"] = 1
        job = service.submit(JobSpec.parse(spec))

        def infer(current: object, ticket: object) -> object:
            entered.set()
            assert release.wait(3)
            assert (current.input_visual if visual else current.input_pcm) == data
            return (glb(), "model/gltf-binary") if visual else {"text": "ignored"}

        service.infer = infer
        lane = "visual" if visual else kind
        service.start_scheduler()
        try:
            assert await asyncio.to_thread(entered.wait, 1)
            service.cancel_job(job, deadline=deadline)
            assert job.host_pending
            assert (job.input_visual if visual else job.input_pcm) == data
            release.set()
            await service.idle(2)
            assert job.input_visual is None and job.input_pcm is None
            assert not job.host_pending and job.result is None
            assert job.state == ("failed" if deadline else "cancelled")
            assert len(service.artifacts) == (1 if visual else 0)
        finally:
            release.set()
            await finish(service)

    asyncio.run(run())


def test_waiting_dependent_retains_input_until_native_completion() -> None:
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        facade = service.facade
        facade.block = True
        image = service.submit(JobSpec.parse({"kind": "image", "priority": "interactive", "text": "x", "seed": 1}))
        artifact = service.publish_visual(png(), "image/png")
        mesh = service.submit(JobSpec.parse({"kind": "image_to_3d", "subject": "living",
                                             "priority": "interactive", "seed": 2,
                                            "input_artifact_id": artifact["artifact_id"],
                                            "depends_on": [image.id]}))
        service.start_scheduler()
        try:
            assert await asyncio.to_thread(facade.entered.wait, 1)
            assert mesh.state == "queued" and mesh.input_visual == png()
            service.artifacts[artifact["artifact_id"]].created -= TTL_SECONDS + 1
            service.prune()
            assert artifact["artifact_id"] not in service.artifacts
            facade.release.set()
            await service.idle(2)
            assert image.state == mesh.state == "succeeded"
            assert mesh.input_visual is None
            assert facade.calls[1] == ("image_to_3d", png(), 2)
        finally:
            facade.release.set()
            await finish(service)

    asyncio.run(run())