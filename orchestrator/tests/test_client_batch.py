"""ServiceClient job graphs over a mock transport: submit, progress, results, cancel."""
from __future__ import annotations

import hashlib
import json
import threading
from uuid import uuid4

import httpx
import pytest

from orchestrator import BatchJob, VisualResult
from orchestrator.client import ServiceClient, ServiceClientError
from orchestrator.service_protocol import PROTOCOL_VERSION
from test_client_visual import glb, png


class BatchService:
    """Scripted batch: each poll advances one step through ``timeline``."""

    def __init__(self, fail_mesh: bool = False) -> None:
        self.instance = str(uuid4())
        self.batch = str(uuid4())
        self.ids = {"chest": str(uuid4()), "chest-mesh": str(uuid4())}
        self.outputs = {"chest": (str(uuid4()), png(), "image/png"),
                        "chest-mesh": (str(uuid4()), glb(), "model/gltf-binary")}
        self.fail_mesh = fail_mesh
        self.timeline = [
            {"chest": ("running", "running"), "chest-mesh": ("queued", "waiting_dependency")},
            {"chest": ("succeeded", "succeeded"), "chest-mesh": ("queued", "waiting_resources")},
            {"chest": ("succeeded", "succeeded"),
             "chest-mesh": ("failed", "failed") if fail_mesh else ("succeeded", "succeeded")},
        ]
        self.step = 0
        self.body: dict = {}
        self.cancelled = threading.Event()
        self.requests: list[httpx.Request] = []

    def identity(self) -> dict:
        return {"protocol_version": PROTOCOL_VERSION, "service_instance_id": self.instance}

    def snapshot(self) -> dict:
        states = self.timeline[min(self.step, len(self.timeline) - 1)]
        if self.cancelled.is_set():
            states = {ref: ("cancelled", "cancelled") for ref in states}
        values = [state for state, _ in states.values()]
        terminal = ("succeeded", "failed", "cancelled")
        if any(value not in terminal for value in values):
            overall = "active"
        elif all(value == "succeeded" for value in values):
            overall = "succeeded"
        else:
            overall = "failed" if "failed" in values else "cancelled"
        phases = {"queued": 0, "waiting_dependency": 0, "waiting_resources": 0, "running": 0}
        for _, phase in states.values():
            if phase in phases:
                phases[phase] += 1
        return {**self.identity(), "v": PROTOCOL_VERSION, "batch_id": self.batch,
                "state": overall, "revision": self.step + 1, "total": 2,
                "done": sum(v in terminal for v in values),
                "succeeded": values.count("succeeded"), "failed": values.count("failed"),
                "cancelled": values.count("cancelled"), "phases": phases,
                "jobs": [{"job_id": self.ids[ref], "ref": ref,
                          "kind": "image" if ref == "chest" else "image_to_3d",
                          "priority": "blocking", "state": state, "phase": phase,
                          "wait": {"reason": "model_busy"} if phase == "waiting_resources"
                          else None, "revision": self.step + 1}
                         for ref, (state, phase) in states.items()]}

    def job(self, ref: str) -> dict:
        artifact, payload, media = self.outputs[ref]
        failed = ref == "chest-mesh" and self.fail_mesh
        return {**self.identity(), "v": PROTOCOL_VERSION, "job_id": self.ids[ref],
                "kind": "image" if ref == "chest" else "image_to_3d", "session_id": None,
                "turn_id": None, "state": "failed" if failed else "succeeded", "revision": 3,
                "host_pending": False,
                "result": None if failed else {
                    "artifact_id": artifact, "media_type": media,
                    "byte_length": len(payload), "sha256": hashlib.sha256(payload).hexdigest(),
                    "seed": 5, "experimental": True},
                "error": {"code": "HOST_FAILED", "message": "x", "retryable": False,
                          "job_id": self.ids[ref]} if failed else None}

    def __call__(self, request: httpx.Request) -> httpx.Response:
        self.requests.append(request)
        path = request.url.path
        if path == "/v1/health/live":
            return httpx.Response(200, json=self.identity())
        if path == "/v1/batches":
            self.body = json.loads(request.content)
            return httpx.Response(202, json=self.snapshot())
        if path == f"/v1/batches/{self.batch}":
            self.step += 1
            return httpx.Response(200, json=self.snapshot())
        if path == f"/v1/batches/{self.batch}/cancel":
            self.cancelled.set()
            return httpx.Response(200, json=self.snapshot())
        for ref, identifier in self.ids.items():
            if path == f"/v1/jobs/{identifier}":
                return httpx.Response(200, json=self.job(ref))
        for artifact, payload, media in self.outputs.values():
            if path == f"/v1/artifacts/{artifact}":
                return httpx.Response(200, content=payload, headers={
                    "content-type": media,
                    "x-content-sha256": hashlib.sha256(payload).hexdigest()})
        raise AssertionError(f"Unexpected request: {request.method} {path}")


def client_for(service: BatchService) -> ServiceClient:
    client = object.__new__(ServiceClient)
    client._closing = threading.Event()
    client._lock = threading.RLock()
    client._jobs = set()
    client._sockets = set()
    client._instance = service.instance
    client._http = httpx.Client(base_url="http://127.0.0.1",
                                transport=httpx.MockTransport(service))
    return client


GRAPH = [
    BatchJob("chest", "image", "blocking", {"text": "wooden chest, white background",
                                             "seed": 5}),
    BatchJob("chest-mesh", "image_to_3d", "blocking", {"seed": 5, "subject": "object"},
             input_job="chest"),
]


def test_run_batch_reports_progress_and_verified_results_in_order():
    service = BatchService()
    client = client_for(service)
    progress, results = [], []
    outcome = client.run_batch(GRAPH, on_progress=progress.append,
                               on_result=lambda ref, result: results.append((ref, result)),
                               poll_interval=0.01, timeout=30)
    assert service.body["jobs"][1] == {"ref": "chest-mesh", "kind": "image_to_3d",
                                       "priority": "blocking", "seed": 5,
                                       "subject": "object", "input_job": "chest"}
    assert [p.revision for p in progress] == [1, 2, 3]
    assert progress[0].jobs[1].phase == "waiting_dependency"
    assert progress[1].jobs[1].wait == {"reason": "model_busy"}
    assert [ref for ref, _ in results] == ["chest", "chest-mesh"]
    assert isinstance(results[0][1], VisualResult) and results[0][1].payload == png()
    assert outcome.progress.state == "succeeded" and not outcome.errors
    assert outcome.results["chest-mesh"].media_type == "model/gltf-binary"


def test_failed_job_is_reported_not_dropped():
    service = BatchService(fail_mesh=True)
    outcome = client_for(service).run_batch(GRAPH, poll_interval=0.01, timeout=30)
    assert outcome.progress.state == "failed"
    assert set(outcome.results) == {"chest"}
    assert outcome.errors["chest-mesh"].code == "HOST_FAILED"


def test_cancellation_cancels_the_whole_batch():
    service = BatchService()
    stop = threading.Event()
    client = client_for(service)
    with pytest.raises(ServiceClientError) as caught:
        client.run_batch(GRAPH, on_progress=lambda progress: stop.set(), cancellation=stop,
                         poll_interval=0.01, timeout=30)
    assert caught.value.code == "CANCELLED"
    assert service.cancelled.is_set()


def test_invalid_graph_is_rejected_before_any_request():
    service = BatchService()
    client = client_for(service)
    bad = [BatchJob("mesh", "image_to_3d", "blocking", {"seed": 1}, input_job="later"),
           BatchJob("later", "image", "blocking", {"text": "x", "seed": 1})]
    with pytest.raises(ServiceClientError) as caught:
        client.submit_batch(bad)
    assert caught.value.phase == "validation" and not service.requests
