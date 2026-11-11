"""Offline TRELLIS.2 provisioning gates; no installation or model downloads."""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess

REVISION = "75fbf0183001ed9876c8dbb35de6b68552ee08bd"
MODEL_KEYS = frozenset({
    "sparse_structure_flow_model", "sparse_structure_decoder", "shape_slat_decoder",
    "shape_slat_flow_model_512", "tex_slat_decoder", "tex_slat_flow_model_512",
})
KERNELS = frozenset({"attention", "flex_gemm", "cumesh", "nvdiffrast", "o_voxel"})


def local_path(value: object, label: str, directory: bool = True) -> Path:
    """Reject remote identifiers, missing paths, and incomplete provisioning."""
    if not isinstance(value, str) or not Path(value).is_absolute():
        raise ValueError(f"missing_local_path:{label}")
    path = Path(value).resolve()
    if not (path.is_dir() if directory else path.is_file()):
        raise ValueError(f"missing_local_path:{label}")
    return path


def check_safetensors(path: Path) -> None:
    """Check header and declared tensor extents without loading large weights."""
    try:
        size = path.stat().st_size
        with path.open("rb") as stream:
            length = struct.unpack("<Q", stream.read(8))[0]
            if not 2 <= length <= min(size - 8, 100 * 1024 ** 2):
                raise ValueError("invalid header length")
            header = json.loads(stream.read(length))
        tensors = [v for k, v in header.items() if k != "__metadata__"]
        if not tensors:
            raise ValueError("no tensors")
        for tensor in tensors:
            begin, end = tensor["data_offsets"]
            if not 0 <= begin < end <= size - 8 - length:
                raise ValueError("truncated tensor")
        if max(t["data_offsets"][1] for t in tensors) != size - 8 - length:
            raise ValueError("incomplete tensor payload")
    except (OSError, ValueError, TypeError, KeyError, struct.error, AttributeError) as exc:
        raise ValueError(f"incomplete_weight:{path}") from exc


def read_local_manifest(config: dict) -> tuple[dict, dict[str, Path]]:
    """Read the official args schema with exactly the six 512 models localized."""
    root = local_path(config.get("trellis2_model"), "trellis2_model")
    document = json.loads((root / "pipeline.json").read_text(encoding="utf-8"))
    if document.get("name") != "Trellis2ImageTo3DPipeline":
        raise ValueError("invalid_pipeline_name")
    args = document["args"]
    if set(args["models"]) != MODEL_KEYS:
        raise ValueError("manifest_must_contain_exactly_six_512_models")
    paths = {}
    for key, value in args["models"].items():
        if not isinstance(value, str) or not value:
            raise ValueError(f"invalid_model_path:{key}")
        path = (root / value).resolve()
        if not path.is_relative_to(root):
            raise ValueError(f"model_outside_local_store:{key}")
        model_config = json.loads(Path(f"{path}.json").read_text(encoding="utf-8"))
        if not isinstance(model_config.get("name"), str) or not isinstance(
                model_config.get("args"), dict):
            raise ValueError(f"invalid_model_config:{key}")
        check_safetensors(Path(f"{path}.safetensors"))
        paths[key] = path
    for prefix in ("sparse_structure", "shape_slat", "tex_slat"):
        sampler = args[f"{prefix}_sampler"]
        if sampler["name"] != "FlowEulerGuidanceIntervalSampler" or not all(
                isinstance(sampler.get(k), dict) for k in ("args", "params")):
            raise ValueError(f"invalid_sampler:{prefix}")
    for prefix in ("shape_slat", "tex_slat"):
        normalization = args[f"{prefix}_normalization"]
        import math

        mean, std = normalization["mean"], normalization["std"]
        if len(mean) != 32 or len(std) != 32 or not all(
                type(v) in (float, int) and math.isfinite(v) for v in mean + std
        ) or not all(v > 0 for v in std):
            raise ValueError(f"invalid_normalization:{prefix}")
    extractor = args["image_cond_model"]
    if extractor["name"] != "DinoV3FeatureExtractor" or not isinstance(
            extractor.get("args"), dict):
        raise ValueError("manifest_requires_dinov3")
    return args, paths


def check_dinov3(config: dict) -> Path:
    root = local_path(config.get("dinov3_model"), "dinov3_model")
    document = json.loads((root / "config.json").read_text(encoding="utf-8"))
    if document.get("model_type") != "dinov3_vit" or document.get("hidden_size") != 1024:
        raise ValueError("dinov3_requires_official_vitl16_1024_features")
    index = root / "model.safetensors.index.json"
    if index.is_file():
        mapping = json.loads(index.read_text(encoding="utf-8"))["weight_map"]
        names = set(mapping.values())
        if not names:
            raise ValueError("dinov3_empty_weight_index")
    else:
        names = {"model.safetensors"}
    for name in names:
        path = (root / name).resolve()
        if not path.is_relative_to(root):
            raise ValueError("dinov3_weight_outside_store")
        check_safetensors(path)
    return root


def check_source(config: dict) -> None:
    checkout = local_path(config.get("trellis2_checkout"), "trellis2_checkout")
    if config.get("trellis2_revision") != REVISION:
        raise ValueError("trellis2_config_revision_mismatch")

    def git(*args: str) -> str:
        return subprocess.check_output(
            ["git", "-C", str(checkout), *args], text=True, timeout=15,
        ).strip("\r\n")

    if git("rev-parse", "HEAD") != REVISION or git(
            "status", "--porcelain", "--untracked-files=no"):
        raise ValueError("trellis2_source_pin_or_cleanliness_mismatch")
    submodules = git("submodule", "status", "--recursive")
    if not submodules or any(line[:1] != " " for line in submodules.splitlines()):
        raise ValueError("trellis2_submodules_not_at_pinned_revisions")
    for line in submodules.splitlines():
        path = line[1:].split()[1]
        if subprocess.check_output(
                ["git", "-C", str(checkout / path), "status", "--porcelain",
                 "--untracked-files=no"], text=True, timeout=15).strip():
            raise ValueError("trellis2_submodule_tracked_changes")


def check_kernel_proof(config: dict) -> None:
    """A module import/boolean is not evidence that Windows CUDA kernels executed."""
    if config.get("trellis2_platform_verified") is not True:
        raise ValueError("trellis2_platform_not_verified")
    proof = local_path(config.get("trellis2_kernel_proof"), "trellis2_kernel_proof", False)
    report = json.loads(proof.read_text(encoding="utf-8"))
    if (report.get("status") != "passed" or report.get("revision") != REVISION
            or Path(report.get("python", "")).resolve()
            != Path(config["trellis2_python"]).resolve()
            or set(report.get("kernels", {})) != KERNELS
            or any(value != "passed" for value in report["kernels"].values())
            or not report.get("cuda_device") or not report.get("torch_version")
            or not report.get("commands")):
        raise ValueError("trellis2_actual_kernel_proof_required")


def check_backend(config: dict, output: Path) -> dict:
    issues: list[str] = []
    if config.get("research_only") is not True:
        issues.append("research_only_must_be_true")
    if config.get("dinov3_terms_accepted") is not True:
        issues.append("dinov3_terms_not_accepted")
    for check in (check_source, read_local_manifest, check_dinov3, check_kernel_proof):
        try:
            check(config)
        except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as exc:
            issues.append(str(exc))
    dependencies = {}
    try:
        executable = local_path(config.get("trellis2_python"), "trellis2_python", False)
        # Discovery only. Native operation proof is a separate, mandatory gate above.
        code = (
            "import importlib.util,json; names=['torch','transformers','safetensors',"
            "'cumesh','flex_gemm','o_voxel','nvdiffrast','flash_attn']; "
            "print(json.dumps({n:importlib.util.find_spec(n) is not None for n in names}))"
        )
        dependencies = json.loads(subprocess.check_output(
            [str(executable), "-c", code], text=True, timeout=30,
            env=dict(os.environ, HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1"),
        ))
        issues.extend(f"missing_dependency:{k}" for k, present in dependencies.items()
                      if not present)
    except (OSError, ValueError, subprocess.SubprocessError) as exc:
        issues.append(str(exc))
    ancestor = output.resolve()
    while not ancestor.exists():
        ancestor = ancestor.parent
    free = shutil.disk_usage(ancestor).free / 1024 ** 3
    if free < 2:
        issues.append("insufficient_run_scratch")
    return {"status": "blocked" if issues else "ready", "issues": issues,
            "free_disk_gib": round(free, 3), "dependencies": dependencies,
            "research_only": True, "commercial_clearance": "not_established",
            "inference": "not_run", "downloads": "none"}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    report = check_backend(json.loads(args.config.read_text(encoding="utf-8")), args.output)
    args.output.mkdir(parents=True, exist_ok=True)
    path = args.output / "trellis2_preflight.json"
    if path.exists():
        parser.error("Preserve prior preflight; choose a fresh output")
    path.write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(json.dumps(report))
    return 0 if report["status"] == "ready" else 2


if __name__ == "__main__":
    raise SystemExit(main())