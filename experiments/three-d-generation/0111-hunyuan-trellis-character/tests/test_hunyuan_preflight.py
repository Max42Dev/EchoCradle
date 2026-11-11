"""Missing provisioning must block before inference or any implicit download."""
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
from hunyuan_preflight import check_backend


def test_unprovisioned_backend_is_blocked(tmp_path: Path) -> None:
    result = check_backend({}, tmp_path)
    assert result["status"] == "blocked"
    assert "missing_local_path:hunyuan_model" in result["issues"]
    assert "missing_local_path:trellis_model" in result["issues"]
    assert "hybrid_platform_not_verified" in result["issues"]
    assert result["inference"] == "not_run"
    assert result["downloads"] == "none"