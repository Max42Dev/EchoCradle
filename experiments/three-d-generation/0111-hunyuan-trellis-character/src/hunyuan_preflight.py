"""Check an independently provisioned hybrid backend; never install or download."""
from __future__ import annotations

import json
from pathlib import Path
import shutil
import subprocess


def check_backend(config: dict, output: Path) -> dict:
    issues = []
    keys = ("hybrid_python", "hybrid_checkout", "hunyuan_model", "trellis_model",
            "dinov2_checkout", "torch_home")
    for key in keys:
        value = config.get(key)
        if not isinstance(value, str) or not Path(value).is_absolute() or not Path(value).exists():
            issues.append(f"missing_local_path:{key}")
    if config.get("hybrid_licenses_reviewed") is not True:
        issues.append("hybrid_licenses_not_reviewed")
    if config.get("hybrid_platform_verified") is not True:
        issues.append("hybrid_platform_not_verified")
    checkout = config.get("hybrid_checkout")
    if isinstance(checkout, str) and Path(checkout).is_dir():
        try:
            revision = subprocess.check_output(
                ["git", "-C", checkout, "rev-parse", "HEAD"], text=True, timeout=10,
            ).strip()
            dirty = subprocess.check_output(
                ["git", "-C", checkout, "status", "--porcelain", "--untracked-files=no"],
                text=True, timeout=10,
            ).strip()
            if revision != config.get("hybrid_revision") or dirty:
                issues.append("hybrid_source_pin_or_cleanliness_mismatch")
            submodules = subprocess.check_output(
                ["git", "-C", checkout, "submodule", "status", "--recursive"],
                text=True, timeout=10,
            )
            if not submodules.strip() or any(line[:1] in ("-", "+", "U")
                                             for line in submodules.splitlines()):
                issues.append("hybrid_submodules_not_at_pinned_revisions")
        except (OSError, subprocess.SubprocessError):
            issues.append("hybrid_source_unverified")
    executable = config.get("hybrid_python")
    modules = {}
    if isinstance(executable, str) and Path(executable).is_file():
        code = (
            "import importlib.util,json; names=['torch','hy3dgen','spconv','nvdiffrast',"
            "'kaolin','diso','open3d','xatlas','flash_attn']; "
            "print(json.dumps({n:importlib.util.find_spec(n) is not None for n in names}))"
        )
        try:
            modules = json.loads(subprocess.check_output(
                [executable, "-c", code], text=True, timeout=30,
            ))
            issues.extend(f"missing_dependency:{name}" for name, present in modules.items()
                          if not present)
        except (OSError, ValueError, subprocess.SubprocessError):
            issues.append("hybrid_environment_probe_failed")
    ancestor = output.resolve()
    while not ancestor.exists():
        ancestor = ancestor.parent
    free = shutil.disk_usage(ancestor).free / 1024 ** 3
    if free < 2:
        issues.append("insufficient_run_scratch")
    return {"status": "blocked" if issues else "ready", "issues": issues,
            "free_disk_gib": round(free, 3), "dependencies": modules,
            "inference": "not_run", "downloads": "none"}