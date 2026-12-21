"""Job graphs in the service: batches, refs, input_job, priorities, propagation, routes."""
from __future__ import annotations

import asyncio
import threading
from uuid import uuid4

import httpx
import pytest

from orchestrator.service import ServiceConfig, create_app
from orchestrator.service_protocol import BatchSpec, JobSpec, ServiceError
from test_service_visual import finish, glb, png, runtime


def image(ref: str, seed: int = 1, priority: str = "blocking", **extra) -> dict:
    return {"ref": ref, "kind": "image", "priority": priority, "text": f"prop {ref}",
            "seed": seed, **extra}


def mesh(ref: str, source: str, seed: int = 1, priority: str = "blocking",
         subject: str = "living", **extra) -> dict:
    return {"ref": ref, "kind": "image_to_3d", "priority": priority, "seed": seed,
            "subject": subject, "input_job": source, **extra}


@pytest.mark.parametrize("jobs,message", [
    ([], "1..32"),
    ([image("a")] * 33, "1..32"),
    ([image("a"), image("a")], "Duplicate"),
    ([mesh("m", "later"), image("later")], "earlier"),
    ([image(str(uuid4()))], "ref"),
    ([{**image("a"), "priority": "urgent"}], "Priority"),
    ([{**image("a"), "session_id": str(uuid4())}], "fields"),
    ([{**image("a"), "idempotency_key": "x"}], "fields"),
    ([{**mesh("m", "a"), "input_artifact_id": str(uuid4())}], "exactly one"),
    ([image("a"), {**mesh("m", "a"), "depends_on": ["a"]}], "already a dependency"),
    ([{"ref": "t", "kind": "text", "priority": "interactive", "text": "x",
       "input_job": "a"}], "fields"),
])
def test_batch_specs_are_strict(jobs, message):
    with pytest.raises(ServiceError, match=message):
        BatchSpec.parse({"jobs": jobs})


def test_single_jobs_need_priority_and_take_only_job_ids():
    with pytest.raises(ServiceError, match="Priority"):
        JobSpec.parse({"kind": "text", "text": "x"})
    with pytest.raises(ServiceError):
        JobSpec.parse({"kind": "text", "priority": "interactive", "text": "x",
                       "depends_on": ["not-a-uuid"]})
    with pytest.raises(ServiceError):
        JobSpec.parse({"kind": "text", "priority": "interactive", "text": "x", "ref": "a"})
    identifier = str(uuid4())
    spec = JobSpec.parse({"kind": "image_to_3d", "subject": "living", "priority": "background", "seed": 1,
                          "input_job": identifier})
    assert spec.input_job == identifier and spec.priority == "background"


def test_graph_passes_outputs_along_and_reports_progress():
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.facade.block = True
        batch = service.submit_batch(BatchSpec.parse({"jobs": [
            image("chest"), mesh("chest-mesh", "chest"),
            image("lamp", seed=2), mesh("lamp-mesh", "lamp", seed=2)]}))
        jobs = {service.jobs[i].spec.ref: service.jobs[i] for i in batch.job_ids}
        assert jobs["chest-mesh"].input_job == jobs["chest"].id
        service.start_scheduler()
        try:
            assert await asyncio.to_thread(service.facade.entered.wait, 1)
            snapshot = service.batch_snapshot(batch)
            assert snapshot["state"] == "active" and snapshot["total"] == 4
            states = {job["ref"]: (job["state"], job["phase"]) for job in snapshot["jobs"]}
            assert states["chest"] == ("running", "running")
            assert states["chest-mesh"] == ("queued", "waiting_dependency")
            assert jobs["chest-mesh"].wait == {"reason": "dependency",
                                               "jobs": [jobs["chest"].id]}
            service.facade.release.set()
            await service.idle(3)
            final = service.batch_snapshot(batch)
            assert final["state"] == "succeeded" and final["done"] == final["succeeded"] == 4
            # The mesh job consumed exactly the image job's PNG.
            calls = [call for call in service.facade.calls if call[0] == "image_to_3d"]
            assert [call[1] for call in calls] == [png(), png()]
            assert [call[2] for call in calls] == [1, 2]
            assert all(job.input_visual is None for job in jobs.values())
            assert jobs["chest-mesh"].snapshot()["timing"]["started_ms"] >= \
                jobs["chest"].snapshot()["timing"]["finished_ms"]
        finally:
            service.facade.release.set()
            await finish(service)

    asyncio.run(run())


def test_failure_cancels_dependents_and_marks_the_batch_failed():
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.facade.bad_output = True  # Every image job fails output validation.
        batch = service.submit_batch(BatchSpec.parse({"jobs": [
            image("a"), mesh("a-mesh", "a"),
            {"ref": "a-rig", "kind": "animate_3d", "priority": "blocking", "seed": 1,
             "input_job": "a-mesh"}]}))
        service.start_scheduler()
        try:
            await service.idle(3)
            jobs = {service.jobs[i].spec.ref: service.jobs[i] for i in batch.job_ids}
            assert jobs["a"].state == "failed" and jobs["a"].error["code"] == "INVALID_OUTPUT"
            for ref in ("a-mesh", "a-rig"):
                assert jobs[ref].state == "cancelled"
                assert jobs[ref].error["code"] == "DEPENDENCY_FAILED"
            assert jobs["a-mesh"].error["details"] == {"dependency_job_id": jobs["a"].id}
            assert service.batch_snapshot(batch)["state"] == "failed"
            assert [call[0] for call in service.facade.calls] == ["image"]
        finally:
            await finish(service)

    asyncio.run(run())


def test_cancelling_a_batch_cancels_running_and_queued_jobs():
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.facade.block = True
        batch = service.submit_batch(BatchSpec.parse({"jobs": [
            image("a"), mesh("a-mesh", "a"), image("b")]}))
        service.start_scheduler()
        try:
            assert await asyncio.to_thread(service.facade.entered.wait, 1)
            service.cancel_batch(batch)
            snapshot = service.batch_snapshot(batch)
            assert snapshot["state"] == "cancelled" and snapshot["cancelled"] == 3
            service.facade.release.set()
            await service.idle(3)
            assert not service.artifacts
            assert [call[0] for call in service.facade.calls] == ["image"]
        finally:
            service.facade.release.set()
            await finish(service)

    asyncio.run(run())


def test_dependencies_on_existing_jobs_and_already_failed_dependencies():
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.start_scheduler()
        try:
            first = service.submit(JobSpec.parse({"kind": "image", "priority": "blocking",
                                                  "text": "x", "seed": 3}))
            await service.idle(2)
            # A finished image can feed a later job by ID; its output is copied now.
            later = service.submit(JobSpec.parse({"kind": "image_to_3d", "subject": "living",
                                                  "priority": "background", "seed": 3,
                                                  "input_job": first.id}))
            assert later.input_visual == png()
            await service.idle(2)
            assert later.state == "succeeded"
            service.cancel_job(later)
            failed = service.submit(JobSpec.parse({"kind": "image", "priority": "blocking",
                                                   "text": "y", "seed": 4}))
            service.cancel_job(failed)
            with pytest.raises(ServiceError) as caught:
                service.submit(JobSpec.parse({"kind": "image_to_3d", "subject": "living",
                                              "priority": "blocking", "seed": 4,
                                              "input_job": failed.id}))
            assert caught.value.code == "DEPENDENCY_FAILED"
            with pytest.raises(ServiceError) as caught:
                service.submit(JobSpec.parse({"kind": "animate_3d", "priority": "blocking",
                                              "seed": 4, "input_job": first.id}))
            assert caught.value.message == "input_job has the wrong kind for this job."
        finally:
            await finish(service)

    asyncio.run(run())


def test_run_deadline_counts_from_start_not_from_submission():
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.facade.block = True
        batch = service.submit_batch(BatchSpec.parse({"jobs": [
            image("slow"), mesh("waits", "slow", deadline_ms=1000)]}))
        waiting = service.jobs[batch.job_ids[1]]
        service.start_scheduler()
        service.housekeeping = asyncio.create_task(service.reaper())
        try:
            assert await asyncio.to_thread(service.facade.entered.wait, 1)
            await asyncio.sleep(1.5)  # Longer than the dependent's run deadline.
            assert waiting.state == "queued" and waiting.phase == "waiting_dependency"
            service.facade.release.set()
            await service.idle(3)
            assert waiting.state == "succeeded"
        finally:
            service.facade.release.set()
            service.housekeeping.cancel()
            await asyncio.gather(service.housekeeping, return_exceptions=True)
            await finish(service)

    asyncio.run(run())


@pytest.mark.parametrize("slow", ["load", "run"])
def test_run_deadline_starts_once_the_model_is_loaded(slow):
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        if slow == "load":
            service.facade.load_seconds = 1.5   # Longer than the run deadline.
        else:
            service.facade.block = True         # The run itself is too long.
        batch = service.submit_batch(BatchSpec.parse({"jobs": [
            image("picture", deadline_ms=1000)]}))
        job = service.jobs[batch.job_ids[0]]
        service.start_scheduler()
        service.housekeeping = asyncio.create_task(service.reaper())
        try:
            for _ in range(60):
                if job.state in ("succeeded", "failed"):
                    break
                await asyncio.sleep(0.1)
            if slow == "load":
                assert job.state == "succeeded"
            else:
                assert job.state == "failed" and job.error["code"] == "DEADLINE_EXCEEDED"
        finally:
            service.facade.release.set()
            service.housekeeping.cancel()
            await asyncio.gather(service.housekeeping, return_exceptions=True)
            await finish(service)

    asyncio.run(run())


def test_batch_routes_submit_poll_and_cancel():
    async def run() -> None:
        app = create_app(ServiceConfig(port=8765), token="offline")
        service = app.state.service
        service.state = "ready"
        from test_service_visual import FakeFacade

        service.facade = FakeFacade()
        service.facade.block = True
        service.loop = asyncio.get_running_loop()
        service.start_scheduler()
        try:
            async with httpx.AsyncClient(
                transport=httpx.ASGITransport(app=app), base_url="http://127.0.0.1:8765",
                headers={"Authorization": "Bearer offline"},
            ) as client:
                response = await client.post("/v1/batches", json={
                    "jobs": [image("a"), mesh("a-mesh", "a")], "idempotency_key": "graph-1"})
                assert response.status_code == 202, response.text
                body = response.json()
                assert [job["ref"] for job in body["jobs"]] == ["a", "a-mesh"]
                again = await client.post("/v1/batches", json={
                    "jobs": [image("a"), mesh("a-mesh", "a")], "idempotency_key": "graph-1"})
                assert again.json()["batch_id"] == body["batch_id"]
                conflict = await client.post("/v1/batches", json={
                    "jobs": [image("b")], "idempotency_key": "graph-1"})
                assert conflict.status_code == 409
                assert await asyncio.to_thread(service.facade.entered.wait, 1)
                polled = (await client.get(f"/v1/batches/{body['batch_id']}")).json()
                assert polled["phases"]["running"] == 1
                assert polled["phases"]["waiting_dependency"] == 1
                mesh_id = body["jobs"][1]["job_id"]
                job = (await client.get(f"/v1/jobs/{mesh_id}")).json()
                assert job["priority"] == "blocking" and job["phase"] == "waiting_dependency"
                assert job["batch_id"] == body["batch_id"] and job["ref"] == "a-mesh"
                cancelled = (await client.post(f"/v1/batches/{body['batch_id']}/cancel")).json()
                assert cancelled["state"] == "cancelled"
                missing = await client.get(f"/v1/batches/{uuid4()}")
                assert missing.status_code == 404
                assert missing.json()["error"]["code"] == "BATCH_NOT_FOUND"
        finally:
            service.facade.release.set()
            await finish(service)

    asyncio.run(run())


def test_interactive_job_overtakes_queued_preparation_on_the_same_model():
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.facade.block = True
        service.start_scheduler()
        try:
            batch = service.submit_batch(BatchSpec.parse({"jobs": [
                image("first"), image("second", seed=2), image("third", seed=3)]}))
            assert await asyncio.to_thread(service.facade.entered.wait, 1)
            urgent = service.submit(JobSpec.parse({"kind": "image", "priority": "interactive",
                                                   "text": "now", "seed": 9}))
            service.facade.release.set()
            await service.idle(3)
            order = [call[2] for call in service.facade.calls]
            # "first" was already running (never interrupted); then the interactive job.
            assert order == [1, 9, 2, 3]
            assert urgent.state == "succeeded"
            assert service.batch_snapshot(batch)["state"] == "succeeded"
        finally:
            service.facade.release.set()
            await finish(service)

    asyncio.run(run())


def test_batch_members_stay_until_the_whole_batch_has_expired():
    async def run() -> None:
        import time as clock

        from orchestrator.service_protocol import TTL_SECONDS
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.facade.block = True
        batch = service.submit_batch(BatchSpec.parse({"jobs": [image("a"), mesh("a-mesh", "a")]}))
        first = service.jobs[batch.job_ids[0]]
        service.start_scheduler()
        try:
            assert await asyncio.to_thread(service.facade.entered.wait, 1)
            service.facade.release.set()
            while first.state != "succeeded":
                await asyncio.sleep(0.01)
            # Long graphs: an early job finished more than the TTL ago is still listed.
            first.completed = clock.monotonic() - TTL_SECONDS - 1
            service.facade.block = False
            mesh_job = service.jobs[batch.job_ids[1]]
            service.prune()
            assert first.id in service.jobs
            assert service.batch_snapshot(batch)["total"] == len(service.batch_snapshot(batch)["jobs"])
            await service.idle(3)
            mesh_job.completed = clock.monotonic() - TTL_SECONDS - 1
            service.prune()
            assert first.id not in service.jobs and batch.id not in service.batches
        finally:
            service.facade.release.set()
            await finish(service)

    asyncio.run(run())


def test_late_running_phase_note_never_contradicts_the_state():
    service = runtime()
    try:
        job = service.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "x"}))
        service._phase(job.id, "running", None)
        snapshot = service.job_snapshot(job)
        assert snapshot["state"] == "queued" and snapshot["phase"] == "queued"
        service._phase(job.id, "waiting_resources", {"reason": "model_busy"})
        assert service.job_snapshot(job)["phase"] == "waiting_resources"
    finally:
        for executor in service.executors.values():
            executor.shutdown(wait=True)


def test_batch_priority_can_be_raised():
    async def run() -> None:
        app = create_app(ServiceConfig(port=8765), token="offline")
        service = app.state.service
        service.state = "ready"
        from test_service_visual import FakeFacade

        service.facade = FakeFacade()
        service.facade.block = True
        service.loop = asyncio.get_running_loop()
        service.start_scheduler()
        try:
            async with httpx.AsyncClient(
                transport=httpx.ASGITransport(app=app), base_url="http://127.0.0.1:8765",
                headers={"Authorization": "Bearer offline"},
            ) as client:
                body = (await client.post("/v1/batches", json={"jobs": [
                    image("a", priority="background"),
                    mesh("a-mesh", "a", priority="background")]})).json()
                assert await asyncio.to_thread(service.facade.entered.wait, 1)
                raised = await client.post(f"/v1/batches/{body['batch_id']}/priority",
                                           json={"priority": "blocking"})
                assert raised.status_code == 200, raised.text
                assert [job["priority"] for job in raised.json()["jobs"]] == ["blocking"] * 2
                mesh_id = body["jobs"][1]["job_id"]
                assert service.scheduler._entries[mesh_id].priority == "blocking"
                assert (await client.get(f"/v1/jobs/{mesh_id}")).json()["priority"] == "blocking"
                # Never lowered.
                again = await client.post(f"/v1/batches/{body['batch_id']}/priority",
                                          json={"priority": "background"})
                assert [job["priority"] for job in again.json()["jobs"]] == ["blocking"] * 2
                bad = await client.post(f"/v1/batches/{body['batch_id']}/priority",
                                        json={"priority": "urgent"})
                assert bad.status_code == 422
                await client.post(f"/v1/batches/{body['batch_id']}/cancel")
        finally:
            service.facade.release.set()
            await finish(service)

    asyncio.run(run())
