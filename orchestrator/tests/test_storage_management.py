"""Offline storage safety regressions; no arbitrary cache content is adopted."""

from __future__ import annotations

import multiprocessing
import os
from dataclasses import replace
from pathlib import Path

import pytest

from orchestrator.catalog import ModelDescriptor, Modality
from orchestrator.storage import (
    InsufficientDiskSpace, InstallEstimate, ManagedStorage,
    StorageBusyError, StorageError,
)
from orchestrator.store import ModelStore


def install(storage: ManagedStorage, key: str, size: int = 10, **kwargs) -> Path:
    with storage.installation(key, InstallEstimate(size), **kwargs) as job:
        payload = job.staging / "payload"
        payload.write_bytes(b"x" * size)
        return job.publish(payload)


def descriptor(**kwargs) -> ModelDescriptor:
    data = dict(id="tiny", modality=Modality.TEXT, family="test", tier=0, quality=1,
                license="MIT", shippable=True, url="https://example.invalid/model",
                size_gb=0.000001, single_file=True)
    return ModelDescriptor(**(data | kwargs))


def test_only_published_assets_are_owned(tmp_path: Path) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        external = tmp_path / "user-model"
        external.write_bytes(b"mine")
        install(storage, "owned")
        proposal = storage.preview_cleanup((), draft_id="draft")
        assert [asset.asset_id for asset in proposal.candidates] == ["owned"]
        result = storage.execute_cleanup(proposal, draft_id="draft")
        assert result.reclaimed_bytes == 10
        assert external.read_bytes() == b"mine"
        assert not storage.snapshot()["assets"]


def test_no_adoption_or_overwrite(tmp_path: Path) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        existing = tmp_path / "owned"
        existing.write_bytes(b"user-data")
        with pytest.raises(StorageError, match="replace/adopt"):
            install(storage, "owned")
        assert existing.read_bytes() == b"user-data"
        assert not storage.snapshot()["assets"]
        assert not list(tmp_path.glob(".staging-*"))


def test_transitive_dependency_pin_and_load_lease(tmp_path: Path) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        install(storage, "dependency")
        install(storage, "parent", dependencies=("dependency",))
        install(storage, "pinned")
        install(storage, "loaded")
        storage.pin("pinned")
        with storage.lease(("loaded",), kind="load"):
            preview = storage.preview_cleanup(("parent",), draft_id="resolved")
            assert not preview.candidates
            assert {key for key, reason in preview.skipped} == {
                "parent", "dependency", "pinned", "loaded"}
        preview = storage.preview_cleanup(("parent",), draft_id="resolved")
        assert [item.asset_id for item in preview.candidates] == ["loaded"]


def test_cleanup_identity_forgery_replay_and_new_lease(tmp_path: Path) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        install(storage, "a")
        preview = storage.preview_cleanup((), draft_id="draft-v1:hardware:catalog")
        with pytest.raises(StorageError, match="identity"):
            storage.execute_cleanup(preview, draft_id="draft-v2")
        with pytest.raises(StorageError, match="altered"):
            storage.execute_cleanup(replace(preview, candidates=()), draft_id=preview.draft_id)
        with storage.lease(("a",)):
            result = storage.execute_cleanup(preview, draft_id=preview.draft_id)
            assert result.outcomes[0].status == "skipped"
        with pytest.raises(StorageError):
            storage.execute_cleanup(preview, draft_id=preview.draft_id)


def test_preview_does_not_delete_new_or_replaced_asset(tmp_path: Path) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        install(storage, "a")
        old = storage.preview_cleanup((), draft_id="draft")
        other = storage.preview_cleanup((), draft_id="draft")
        storage.execute_cleanup(other, draft_id="draft")
        install(storage, "a", 20)
        install(storage, "b")
        result = storage.execute_cleanup(old, draft_id="draft")
        assert result.outcomes[0].status == "skipped"
        assert (tmp_path / "a").stat().st_size == 20
        assert (tmp_path / "b").exists()


def test_lru_eviction_stops_when_capacity_recovered(tmp_path: Path) -> None:
    def free(path: Path) -> int:
        return 100 - sum(p.stat().st_size for p in path.iterdir() if p.is_file())

    with ManagedStorage(tmp_path, min_free_gib=0, free_bytes=free) as storage:
        install(storage, "old", 20)
        install(storage, "new", 20)
        storage.touch("old")
        with storage.installation("incoming", InstallEstimate(70)):
            assert (tmp_path / "old").exists()
            assert not (tmp_path / "new").exists()
        assert set(storage.snapshot()["assets"]) == {"old"}


def test_insufficient_disk_and_eviction_manifest_remains_accurate(tmp_path: Path) -> None:
    def free(path: Path) -> int:
        return 30 - sum(p.stat().st_size for p in path.iterdir() if p.is_file())

    with ManagedStorage(tmp_path, min_free_gib=0, free_bytes=free) as storage:
        install(storage, "unused", 10)
        with pytest.raises(InsufficientDiskSpace) as caught:
            storage.installation("large", InstallEstimate(100), capability="image")
        assert caught.value.to_dict() == dict(
            code="INSUFFICIENT_DISK_SPACE", required_bytes=100, free_bytes=30,
            reclaimable_bytes=10, capability="image", retryable=True)
        assert not storage.snapshot()["assets"]
        assert not storage.snapshot()["installations"]


def test_install_overhead_floor_and_reservation_coordination(tmp_path: Path) -> None:
    estimate = InstallEstimate(50, extracted_bytes=20, temporary_bytes=5,
                               retained_archive_bytes=5, resumable_bytes=10)
    assert estimate.additional_bytes == 70
    with ManagedStorage(tmp_path, min_free_gib=10 / 1024 ** 3,
                        free_bytes=lambda _: 100) as first:
        with ManagedStorage(tmp_path, min_free_gib=0, free_bytes=lambda _: 100) as second:
            with first.installation("one", estimate):
                with pytest.raises(StorageBusyError):
                    second.installation("one", InstallEstimate(1))
                with pytest.raises(InsufficientDiskSpace):
                    second.installation("two", InstallEstimate(40))
            assert not second.snapshot()["installations"]


def test_prepublication_rechecks_external_disk_use(tmp_path: Path) -> None:
    free = [100]
    with ManagedStorage(tmp_path, min_free_gib=10 / 1024 ** 3,
                        free_bytes=lambda _: free[0]) as storage:
        with storage.installation("a", InstallEstimate(50)) as job:
            payload = job.staging / "payload"
            payload.write_bytes(b"data")
            free[0] = 2
            with pytest.raises(InsufficientDiskSpace):
                job.publish(payload)
        assert not (tmp_path / "a").exists()


def test_locked_delete_reports_failure_and_zero_reclaimed(tmp_path: Path, monkeypatch) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        install(storage, "locked")
        preview = storage.preview_cleanup((), draft_id="draft")
        monkeypatch.setattr("orchestrator.storage._remove_tree",
                            lambda path: (_ for _ in ()).throw(PermissionError("locked")))
        result = storage.execute_cleanup(preview, draft_id="draft")
        assert result.reclaimed_bytes == 0
        assert result.outcomes[0].status == "failed"
        assert "locked" in result.outcomes[0].error
        assert "locked" in storage.snapshot()["assets"]


def test_partial_delete_reports_only_removed_bytes(tmp_path: Path, monkeypatch) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        with storage.installation("directory", InstallEstimate(20)) as job:
            payload = job.staging / "payload"
            payload.mkdir()
            (payload / "first").write_bytes(b"12345")
            (payload / "second").write_bytes(b"1234567")
            job.publish(payload)
        preview = storage.preview_cleanup((), draft_id="draft")

        def partial(path: Path) -> None:
            (path / "first").unlink()
            raise PermissionError("second is locked")

        monkeypatch.setattr("orchestrator.storage._remove_tree", partial)
        result = storage.execute_cleanup(preview, draft_id="draft")
        assert result.reclaimed_bytes == 5
        assert storage.snapshot()["assets"]["directory"]["actual_bytes"] == 7


def test_symlinks_are_never_deleted(tmp_path: Path) -> None:
    outside = tmp_path / "outside"
    outside.write_bytes(b"precious")
    root = tmp_path / "cache"
    with ManagedStorage(root, min_free_gib=0) as storage:
        owned = install(storage, "a")
        owned.unlink()
        try:
            owned.symlink_to(outside)
        except OSError:
            pytest.skip("Symlink creation needs Windows developer mode or privileges")
        preview = storage.preview_cleanup((), draft_id="draft")
        assert not preview.candidates
        assert outside.read_bytes() == b"precious"


def test_staging_cannot_publish_external_payload(tmp_path: Path) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        outside = tmp_path / "external"
        outside.write_bytes(b"user")
        with storage.installation("a", InstallEstimate(5)) as job:
            with pytest.raises(StorageError, match="outside"):
                job.publish(outside)
        assert outside.read_bytes() == b"user"


def test_replaced_owned_path_is_not_adopted_by_cleanup(tmp_path: Path) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        target = install(storage, "a")
        preview = storage.preview_cleanup((), draft_id="draft")
        replacement = tmp_path / "replacement"
        replacement.write_bytes(b"unowned replacement")
        replacement.replace(target)
        result = storage.execute_cleanup(preview, draft_id="draft")
        assert result.outcomes[0].status == "failed"
        assert result.reclaimed_bytes == 0
        assert target.read_bytes() == b"unowned replacement"


def test_nested_link_rejected_at_publication(tmp_path: Path) -> None:
    outside = tmp_path / "outside"
    outside.write_bytes(b"user")
    with ManagedStorage(tmp_path / "cache", min_free_gib=0) as storage:
        with storage.installation("a", InstallEstimate(10)) as job:
            payload = job.staging / "payload"
            payload.mkdir()
            link = payload / "link"
            try:
                link.symlink_to(outside)
            except OSError:
                pytest.skip("Symlink creation not permitted")
            try:
                with pytest.raises(StorageError, match="linked/reparse"):
                    job.publish(payload)
            finally:
                link.unlink()  # Do not ask managed cleanup to follow/remove a link.
        assert outside.read_bytes() == b"user"


def _process_lease(root: str, ready, release) -> None:
    with ManagedStorage(Path(root), min_free_gib=0) as storage:
        with storage.lease(("shared",), kind="load"):
            ready.set()
            release.wait(15)


def _abandoned_install(root: str, ready) -> None:
    storage = ManagedStorage(Path(root), min_free_gib=0)
    job = storage.installation("abandoned", InstallEstimate(100))
    (job.staging / "partial").write_bytes(b"partial")
    ready.set()
    os._exit(0)


def test_live_cross_process_lease_and_crashed_process_recovery(tmp_path: Path) -> None:
    context = multiprocessing.get_context("spawn")
    ready, release = context.Event(), context.Event()
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        install(storage, "shared")
        process = context.Process(target=_process_lease, args=(str(tmp_path), ready, release))
        process.start()
        try:
            assert ready.wait(15)
            assert not storage.preview_cleanup((), draft_id="draft").candidates
        finally:
            release.set()
            process.join(15)
            if process.is_alive():
                process.terminate()
                process.join()
        assert process.exitcode == 0
        assert storage.preview_cleanup((), draft_id="draft").candidates

        ready = context.Event()
        process = context.Process(target=_abandoned_install, args=(str(tmp_path), ready))
        process.start()
        try:
            assert ready.wait(15)
            process.join(15)
            assert process.exitcode == 0
            assert not storage.snapshot()["installations"]
            assert not list(tmp_path.glob(".staging-*"))
        finally:
            if process.is_alive():
                process.terminate()
                process.join()


def test_model_ensure_registers_only_new_downloads(tmp_path: Path, monkeypatch) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        store = ModelStore(tmp_path, storage=storage)
        model = descriptor()
        monkeypatch.setattr(store, "_fetch_file", lambda url, dest, label, progress:
                            dest.write_bytes(b"downloaded"))
        assert store.ensure(model).path.read_bytes() == b"downloaded"
        assert storage.snapshot()["assets"][model.id]["actual_bytes"] == 10
        store.remove(model)
        store.path_for(model).write_bytes(b"external")
        store.ensure(model)
        assert not storage.snapshot()["assets"]
        with pytest.raises(StorageError, match="unowned"):
            store.remove(model)


def test_download_does_not_hold_store_coordination_lock(tmp_path: Path, monkeypatch) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        with ManagedStorage(tmp_path, min_free_gib=0) as other:
            store = ModelStore(tmp_path, storage=storage)

            def fetch(url, dest, label, progress) -> None:
                assert other.snapshot()["installations"]
                with other.lease(("tiny",), kind="load"):
                    dest.write_bytes(b"downloaded")

            monkeypatch.setattr(store, "_fetch_file", fetch)
            store.ensure(descriptor())


def test_model_install_records_dependencies(tmp_path: Path, monkeypatch) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        store = ModelStore(tmp_path, storage=storage)
        install(storage, "runtime", kind="runtime")
        monkeypatch.setattr(store, "_fetch_file", lambda url, dest, label, progress:
                            dest.write_bytes(b"weights"))
        store.ensure(descriptor(), dependencies=("runtime",))
        assert storage.snapshot()["assets"]["tiny"]["dependencies"] == ["runtime"]
        preview = storage.preview_cleanup(("tiny",), draft_id="draft",
                                          kinds=("model", "runtime"))
        assert not preview.candidates


@pytest.mark.parametrize("key", ["../escape", "nested/path", "C:drive", ".."])
def test_unsafe_model_paths_fail_before_network(tmp_path: Path, key: str) -> None:
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        with pytest.raises(StorageError):
            ModelStore(tmp_path, storage=storage).ensure(descriptor(id=key))


@pytest.mark.parametrize("value", [-1, float("inf"), float("nan")])
def test_invalid_storage_floor(tmp_path: Path, value: float) -> None:
    with pytest.raises(ValueError):
        ManagedStorage(tmp_path, min_free_gib=value)