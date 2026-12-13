"""Scheduling, rollback and quotas with fake hosts/transports only."""

import asyncio
import threading
import time
from collections.abc import Iterator
from concurrent.futures import CancelledError
from contextlib import contextmanager
from pathlib import Path
from types import SimpleNamespace
from uuid import uuid4

import pytest

from orchestrator.pipelines import EligibilityEvidence, PipelineDescriptor
from orchestrator.provisioning import AssetAdapter, ProvisioningCoordinator
from orchestrator.service import ServiceConfig, _Connection, _Runtime, _Session
from orchestrator.service_protocol import JSON_LIMIT, JobSpec, ServiceError, TTL_SECONDS
from orchestrator.storage import ManagedStorage
from service_fakes import facade


def make_runtime() -> _Runtime:
    runtime = _Runtime(ServiceConfig(), None, None)
    runtime.state = "ready"
    runtime.facade = facade()
    return runtime


async def finish(runtime: _Runtime) -> None:
    if runtime.scheduler is not None:
        runtime.scheduler.stop()
    if runtime.housekeeping:
        runtime.housekeeping.cancel()
    await asyncio.gather(*([runtime.housekeeping] if runtime.housekeeping else []),
                         return_exceptions=True)
    for task in list(runtime.socket_cleanup):
        task.cancel()
    await asyncio.gather(*runtime.socket_cleanup, return_exceptions=True)
    for executor in runtime.executors.values():
        executor.shutdown(wait=True)


def test_stalled_close_cannot_hold_lane_or_reaper() -> None:
    async def run() -> None:
        runtime = make_runtime()
        runtime.loop = asyncio.get_running_loop()
        close_started = asyncio.Event()
        close_cancelled = asyncio.Event()

        class Socket:
            async def close(self, **kwargs: object) -> None:
                close_started.set()
                try:
                    await asyncio.Event().wait()
                finally:
                    close_cancelled.set()

        sid = str(uuid4())
        session = _Session(sid, [])
        runtime.sessions[sid] = session
        connection = _Connection(runtime, session, Socket())
        connection.accepted = True
        session.connection = connection

        async def emit(*args: object) -> None:
            raise ServiceError("SOCKET_LOST", "lost", 409)

        connection.emit = emit
        first = runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "first", "session_id": sid}))
        second = runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "second"}))
        runtime.infer = lambda job, ticket: {"text": "ok", "calls": []}
        runtime.start_scheduler()
        runtime.housekeeping = asyncio.create_task(runtime.reaper())
        try:
            await runtime.idle(0.5)
            assert first.state == "cancelled" and not first.host_pending
            assert second.state == "succeeded"
            assert session.connection is None
            await asyncio.wait_for(close_started.wait(), 0.1)
            assert runtime.socket_cleanup
            # Reaper still reaches unrelated session expiry while close stalls.
            sid2 = str(uuid4())
            runtime.sessions[sid2] = _Session(sid2, [], disconnected_at=time.monotonic() - 61)
            async def reaped() -> None:
                while sid2 in runtime.sessions:
                    await asyncio.sleep(0)
            await asyncio.wait_for(reaped(), 0.5)
            await asyncio.wait_for(close_cancelled.wait(), 1.5)
            assert runtime.scheduler._thread.is_alive()
        finally:
            await finish(runtime)

    asyncio.run(run())


def test_partial_startup_rolls_back_once_and_sanitizes_error() -> None:
    async def run() -> None:
        runtime = make_runtime()
        runtime.state = "starting"
        runtime.loop = asyncio.get_running_loop()
        events = []
        runtime.store_lock = SimpleNamespace(release=lambda: events.append("release"))

        def load() -> dict:
            events.append("load-text")
            runtime.facade = SimpleNamespace(stop=lambda: events.append("stop"))
            raise RuntimeError("secret path/native traceback")

        runtime._load_profile = load
        try:
            await runtime.load_profile()
            assert runtime.state == "failed"
            assert runtime.startup_error["code"] == "STARTUP_FAILED"
            assert "secret" not in str(runtime.startup_error)
            assert events == ["load-text", "stop", "release"]
            await runtime.stop()
            await runtime.stop()
            assert events == ["load-text", "stop", "release"]
        finally:
            await finish(runtime)

    asyncio.run(run())


def test_cancelled_startup_never_unloads_pending_native_work() -> None:
    async def run() -> None:
        runtime = make_runtime()
        runtime.state = "starting"
        runtime.loop = asyncio.get_running_loop()
        entered = asyncio.Event()
        release = threading.Event()
        events = []
        runtime.store_lock = SimpleNamespace(release=lambda: events.append("release"))

        def load() -> dict:
            runtime.facade = SimpleNamespace(stop=lambda: events.append("stop"))
            runtime.loop.call_soon_threadsafe(entered.set)
            release.wait(3)
            events.append("native-return")
            return {"probe": None, "planned": {}, "actual": {}}

        runtime._load_profile = load
        task = asyncio.create_task(runtime.load_profile())
        runtime.startup_task = task
        try:
            await asyncio.wait_for(entered.wait(), 1)
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
            assert events == [] and runtime.native_pending
            release.set()
            await asyncio.wait_for(runtime.startup_task, 1)
            assert events == ["native-return", "stop", "release"]
        finally:
            release.set()
            await finish(runtime)

    asyncio.run(run())


def test_failed_unload_keeps_store_lock_and_does_not_retry() -> None:
    async def run() -> None:
        runtime = make_runtime()
        runtime.state = "starting"
        runtime.loop = asyncio.get_running_loop()
        events = []
        runtime.store_lock = SimpleNamespace(release=lambda: events.append("release"))

        def stop() -> None:
            events.append("stop")
            raise RuntimeError("private unload failure")

        def load() -> dict:
            runtime.facade = SimpleNamespace(stop=stop)
            raise RuntimeError("private load failure")

        runtime._load_profile = load
        try:
            await runtime.load_profile()
            assert runtime.state == "failed" and events == ["stop"]
            await runtime.stop()
            await runtime.stop()
            assert runtime.state == "draining" and events == ["stop"]
        finally:
            await finish(runtime)

    asyncio.run(run())


@pytest.mark.parametrize("cancel_worker_twice", [False, True])
def test_cancelled_native_job_reserves_capacity_until_return(cancel_worker_twice: bool) -> None:
    async def run() -> None:
        runtime = make_runtime()
        runtime.loop = asyncio.get_running_loop()
        entered = asyncio.Event()
        release = threading.Event()
        events = []
        runtime.facade = facade(stop=lambda: events.append("stop"))
        runtime.store_lock = SimpleNamespace(release=lambda: events.append("release"))

        def infer(job: object, ticket: object) -> dict:
            runtime.loop.call_soon_threadsafe(entered.set)
            release.wait(3)
            events.append("native-return")
            return {"text": "late", "calls": []}

        runtime.infer = infer
        runs: list[asyncio.Task] = []
        original = runtime.run_job

        async def tracked(identifier: str, ticket: object) -> None:
            runs.append(asyncio.current_task())
            await original(identifier, ticket)

        runtime.run_job = tracked
        runtime.start_scheduler()
        job = runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "test"}))
        try:
            await asyncio.wait_for(entered.wait(), 1)
            runtime.cancel_job(job)
            assert job.state == "cancelled" and job.host_pending
            job.completed = time.monotonic() - TTL_SECONDS - 1
            runtime.prune()
            assert job.id in runtime.jobs
            if cancel_worker_twice:
                worker = runs[0]
                worker.cancel()
                await asyncio.sleep(0)
                worker.cancel()
                await asyncio.gather(worker, return_exceptions=True)
                assert job.host_pending and runtime.native_pending
            shutdown = asyncio.create_task(runtime.stop())
            await asyncio.sleep(0)
            assert events == []
            release.set()
            await asyncio.wait_for(shutdown, 1)
            assert events == ["native-return", "stop", "release"]
            assert not job.host_pending and job.result is None
            assert runtime.state == "stopped"
        finally:
            release.set()
            await finish(runtime)

    asyncio.run(run())


def test_shutdown_cancels_dependency_waiters_but_retains_ownership_until_adapter_exit(
    tmp_path: Path,
) -> None:
    async def run() -> None:
        runtime = make_runtime()
        runtime.loop = asyncio.get_running_loop()
        entered = asyncio.Event()
        cancelled = asyncio.Event()
        stopping = asyncio.Event()
        release = threading.Event()
        events: list[str] = []

        def selection(capability: str, asset: str) -> PipelineDescriptor:
            return PipelineDescriptor(
                id=f"{capability}-fixture", capability=capability, model_ids=(),
                asset_ids=(asset,), peak_vram_gib=0, resident_vram_gib=0,
                peak_ram_gib=1, quality=1, devices=("cpu",), adapter="fixture",
                stack_complete=True, eligibility_evidence=(EligibilityEvidence(
                    asset_id=asset, revision="fixture-sha", license_expression="MIT",
                    license_source="https://example.invalid/LICENSE",
                    download_source="https://example.invalid/artifact",
                    checked_at="2026-10-25", eu_commercial=True, anonymous_download=True,
                ),),
            )

        def ensure(cancel: threading.Event, report: object) -> None:
            runtime.loop.call_soon_threadsafe(entered.set)
            assert cancel.wait(5)
            runtime.loop.call_soon_threadsafe(cancelled.set)
            assert release.wait(5)
            events.append("adapter-return")
            raise CancelledError()

        def unexpected(cancel: threading.Event, report: object) -> None:
            pytest.fail("Queued provisioning must not run during shutdown")

        with ManagedStorage(tmp_path, min_free_gib=0) as storage:
            coordinator = ProvisioningCoordinator(
                {"agentic": selection("agentic", "model"),
                 "tts": selection("tts", "voice")},
                {"model": AssetAdapter("model", ensure, lambda: False),
                 "voice": AssetAdapter("voice", unexpected, lambda: False)},
                storage=storage, startup_prefetch=False,
            )
            futures = {}

            def prepare(capability: str):
                # Jobs wait for provisioning in the scheduler, never on an executor.
                if capability not in futures:
                    futures[capability] = coordinator.request(capability)
                return futures[capability]

            def admit(*args: object, **kwargs: object) -> None:
                pytest.fail("Cancelled dependency must not reach admission")

            def stop() -> None:
                runtime.loop.call_soon_threadsafe(stopping.set)
                coordinator.stop()
                events.append("stop")

            runtime.facade = facade(provisioning=coordinator, prepare=prepare, admit=admit,
                                    stop=stop)
            runtime.model_store = SimpleNamespace(close=lambda: events.append("store-close"))
            runtime.store_lock = SimpleNamespace(release=lambda: events.append("release"))
            active = runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "active"}))
            queued = runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "queued"}))
            runtime.start_scheduler()
            shutdown = None
            try:
                await asyncio.wait_for(entered.wait(), 1)
                pending = coordinator.request("tts")
                shutdown = asyncio.create_task(runtime.stop())
                await asyncio.wait_for(cancelled.wait(), 1)
                # Native dependency waiters drain even while the adapter unwinds.
                await asyncio.wait_for(stopping.wait(), 1)
                assert futures["agentic"].cancelled() and pending.cancelled()
                assert active.state == queued.state == "cancelled"
                assert not active.host_pending and not runtime.native_pending
                assert active.result is None and queued.result is None
                assert not shutdown.done() and runtime.state == "draining"
                assert storage.snapshot()["leases"]
                assert events == []
                release.set()
                await asyncio.wait_for(shutdown, 1)
                assert events == ["adapter-return", "stop", "store-close", "release"]
                assert not storage.snapshot()["leases"]
                assert not coordinator._thread.is_alive()
                assert runtime.state == "stopped"
                await runtime.stop()
                assert events.count("release") == 1
            finally:
                release.set()
                await asyncio.to_thread(coordinator.stop)
                if shutdown is not None:
                    await asyncio.wait_for(shutdown, 2)
                await finish(runtime)

    asyncio.run(run())


def test_request_stop_is_nonblocking_idempotent_and_retains_lease(tmp_path: Path) -> None:
    # No adapters are needed to verify the signal never releases selection ownership.
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        coordinator = ProvisioningCoordinator({}, {}, storage=storage, startup_prefetch=False)
        coordinator.start()
        try:
            coordinator.request_stop()
            coordinator.request_stop()
            assert storage.snapshot()["leases"]
            with pytest.raises(RuntimeError, match="stopped"):
                coordinator.start()
        finally:
            coordinator.stop(timeout=1)
        assert not storage.snapshot()["leases"]


def test_multibyte_stt_is_failed_before_success() -> None:
    async def run() -> None:
        runtime = make_runtime()
        runtime.loop = asyncio.get_running_loop()
        artifact = runtime.publish(b"\0\0", 16000)
        job = runtime.submit(JobSpec.parse({"kind": "stt", "priority": "interactive", "input_artifact_id": artifact["artifact_id"]}))
        runtime.infer = lambda job, ticket: {"text": "🙂" * (JSON_LIMIT // 4 + 1)}
        runtime.start_scheduler()
        try:
            await runtime.idle(1)
            assert job.state == "failed" and job.result is None
            assert job.error["code"] == "OUTPUT_LIMIT"
            assert not job.host_pending and job.input_pcm is None
            runtime.job_snapshot(job)
        finally:
            await finish(runtime)

    asyncio.run(run())


def test_idempotency_quota_and_expiry_accounting() -> None:
    runtime = make_runtime()
    try:
        spec = JobSpec.parse({"kind": "text", "priority": "interactive", "text": "test", "idempotency_key": "one"})
        first = runtime.submit(spec)
        assert runtime.submit(spec) is first
        with pytest.raises(ServiceError) as caught:
            runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "changed", "idempotency_key": "one"}))
        assert caught.value.code == "IDEMPOTENCY_CONFLICT"
        for _ in range(63):
            runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "test"}))
        artifact = runtime.publish(b"\0\0", 16000)
        with pytest.raises(ServiceError) as caught:
            runtime.submit(JobSpec.parse({"kind": "stt", "priority": "interactive", "input_artifact_id": artifact["artifact_id"]}))
        assert caught.value.code == "RESOURCE_BUSY"
        # Definite admission rejection does not consume the uploaded artifact.
        assert artifact["artifact_id"] in runtime.artifacts
        with pytest.raises(ServiceError) as caught:
            runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "overflow"}))
        assert caught.value.code == "RESOURCE_BUSY"
        for job in list(runtime.jobs.values()):
            runtime.cancel_job(job)
            job.completed = time.monotonic() - TTL_SECONDS - 1
        assert not runtime.scheduler.snapshot()["queued"]
        runtime.artifacts[artifact["artifact_id"]].created -= TTL_SECONDS + 1
        runtime.prune()
        assert not runtime.jobs and not runtime.idempotency
        assert not runtime.artifacts and runtime.artifact_bytes == 0
        assert runtime.submit(spec).id != first.id
    finally:
        for executor in runtime.executors.values():
            executor.shutdown(wait=True)


def test_retained_job_quota_and_cancel_queue_accounting() -> None:
    runtime = make_runtime()
    try:
        for _ in range(256):
            job = runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "test"}))
            runtime.cancel_job(job)
        assert not runtime.scheduler.snapshot()["queued"]
        with pytest.raises(ServiceError) as caught:
            runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "test"}))
        assert caught.value.code == "RESOURCE_BUSY"
        for job in runtime.jobs.values():
            job.completed = time.monotonic() - TTL_SECONDS - 1
        runtime.prune()
        assert not runtime.jobs
        runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "test"}))
    finally:
        for executor in runtime.executors.values():
            executor.shutdown(wait=True)