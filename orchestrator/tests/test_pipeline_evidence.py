"""Offline regressions for the 2026-10-25 product eligibility audit."""

from dataclasses import replace
from pathlib import Path

import pytest

from orchestrator import pipelines
from orchestrator.catalog import Catalog
from orchestrator.pipelines import PipelineCatalog


def test_every_inventory_model_has_descriptor_bound_audit() -> None:
    audit = pipelines._load_evidence()
    assert audit["checked_at"] == "2026-10-25"
    assert audit["complete_stack_approvals"] == []
    for model in Catalog.default():
        record = audit["models"][model.id]
        assert record["descriptor_sha256"] == pipelines._deployment_fingerprint(model)
        assert record["head_status"] == 200
        assert record["anonymous_download"] is True
        sizes = ([d["size_bytes"] for d in record["downloads"]] if model.downloads
                 else [record["size_bytes"]])
        assert sizes and all(size > 0 for size in sizes)
        assert record["revision"] not in ("main", "latest", "master")


def test_primary_license_approval_does_not_approve_native_stack() -> None:
    catalog = PipelineCatalog.default()
    for model_id in ("qwen2.5-1.5b-instruct-q4km", "granite-4.2-8b-q4km",
                     "qwen3-8b-q4km", "whisper-base-en"):
        device = "cpu" if model_id == "whisper-base-en" else "cuda"
        pipeline = catalog.get(f"{model_id}:{device}")
        assert pipeline.eligibility_evidence[0].verified
        assert not pipeline.stack_complete
        assert pipeline.eligible
        assert not pipeline.distribution_eligible
        # llama.cpp preallocates its device memory: resident equals the peak.
        assert pipeline.resident_vram_gib == (pipeline.peak_vram_gib
                                              if device == "cuda" else None)
        assert "unmeasured" in pipeline.workload_limits["resource_profile"]
    assert all(p.eligible for p in catalog if p.adapter != "visual-worker")
    assert not any(p.distribution_eligible for p in catalog)


def test_non_open_models_are_flagged_but_still_selectable() -> None:
    flagged = {m.id for m in Catalog.default() if m.removal_flag}
    assert flagged == {"piper-en-amy-low", "piper-en-lessac-medium"}
    for pipeline in PipelineCatalog.default():
        if set(pipeline.model_ids) & flagged:
            assert pipeline.eligible
            assert any(w.startswith("Flagged for removal") for w in pipeline.audit_warnings)


def test_qwen_3b_research_license_overrides_wrong_inventory_label() -> None:
    model = Catalog.default().get("qwen2.5-3b-instruct-q4km")
    assert not model.shippable
    assert model.license == "Qwen Research License"
    pipeline = PipelineCatalog.default().get(f"{model.id}:cuda")
    assert not pipeline.eligibility_evidence[0].eu_commercial
    assert pipeline.eligible
    assert not pipeline.distribution_eligible
    assert any("Research License" in reason for reason in pipeline.audit_reasons)


@pytest.mark.parametrize("changes", [
    {"url": "https://example.invalid/replacement.gguf"},
    {"params": {"context": 32768}},
    {"files": ("replacement.onnx",)},
])
def test_same_id_cannot_inherit_evidence_for_changed_deployment(changes) -> None:
    original = Catalog.default().get("granite-4.2-8b-q4km")
    inventory = Catalog([replace(original, **changes)])
    pipeline = PipelineCatalog.default(inventory).get(f"{original.id}:cuda")
    assert not pipeline.eligibility_evidence
    assert pipeline.eligible
    assert not pipeline.distribution_eligible
    assert any("matching exact deployment" in r for r in pipeline.audit_reasons)


def test_agentic_text_uses_cuda_deployment_only() -> None:
    catalog = PipelineCatalog.default()
    cuda = catalog.get("granite-4.2-8b-q4km:cuda")
    assert "cuda-12.4" in cuda.asset_ids[1]
    assert cuda.adapter_options["n_gpu_layers"] == 99
    assert not any(p.capability == "agentic" and "cpu" in p.devices for p in catalog)
    model = Catalog.default().get("granite-4.2-8b-q4km")
    evidence = cuda.eligibility_evidence[0]
    assert model.url == evidence.download_source
    assert f"/resolve/{evidence.revision}/" in model.url
    assert not any("floating" in reason for reason in cuda.audit_reasons)
    assert cuda.eligible
    assert not cuda.distribution_eligible  # Pinning does not clear the complete stack.


def test_stt_does_not_bypass_tts_enabled_sherpa_binary() -> None:
    pipeline = PipelineCatalog.default().get("whisper-base-en:cpu")
    assert "silero-vad" in pipeline.asset_ids
    assert any("GPL-3.0-or-later" in reason for reason in pipeline.audit_reasons)
    assert any("unpinned" in reason for reason in pipeline.audit_reasons)
    assert pipeline.eligible
    assert not pipeline.distribution_eligible


@pytest.mark.parametrize("content", [None, "{", "[]", '{"schema_version": 2}',
    '{"schema_version": 1, "checked_at": "2026-10-25", "models": {"bad": {}}}',
])
def test_missing_or_malformed_evidence_only_fails_distribution_closed(monkeypatch, content) -> None:
    def read_evidence(path: Path, *args, **kwargs) -> str:
        if path.name == "pipeline_evidence.json":
            if content is None:
                raise FileNotFoundError(path)
            return content
        return original(path, *args, **kwargs)

    original = Path.read_text
    monkeypatch.setattr(Path, "read_text", read_evidence)
    catalog = PipelineCatalog.default()
    assert all(p.eligible for p in catalog if p.adapter != "visual-worker")
    assert not any(p.distribution_eligible for p in catalog)
    assert all(not p.eligibility_evidence for p in catalog)


def test_published_checksums_are_not_invented_for_old_assets() -> None:
    audit = pipelines._load_evidence()
    assert audit["models"]["whisper-base-en"]["sha256"] is None
    assert audit["models"]["sensevoice-small"]["sha256"] is None
    assert len(audit["models"]["silero-vad"]["sha256"]) == 64
    for record in audit["models"].values():
        if record["sha256"] is not None:
            assert len(record["sha256"]) == 64
            int(record["sha256"], 16)