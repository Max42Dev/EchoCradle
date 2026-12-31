"""Prepare Qwen4 for the Strata engine without its 24 GB copy of the model (exp. 0124).

Strata's setup rewrites the whole GGUF only to split a few merged dense tensors. This writes
the dense tensors alone and a pack whose expert table points into the original file.

    <strata python> strata_prepare.py <strata control dir> <shard 1> <dense gguf> <pack dir>
"""

from __future__ import annotations

import sys
from pathlib import Path

control, shard, DENSE, pack = (Path(a) for a in sys.argv[1:5])
sys.path[:0] = [str(control), str(control / "tools")]
import iq_pack  # noqa: E402
import qwen4_split_gguf as split  # noqa: E402
from strata_control import qwen4_family  # noqa: E402


class DenseReader(split.gguf.GGUFReader):
    """The published file without its routed experts."""

    def __init__(self, path: str) -> None:
        super().__init__(path)
        self.tensors = [t for t in self.tensors if not split.ROUTED_EXPERTS.match(t.name)]
        # The declared total counts the experts too; the tool would look for them in shard 2.
        self.fields.pop("split.tensors.count", None)


class Published(iq_pack.Model):
    """The published shard alone (its second shard holds only the n-gram table)."""

    def __init__(self, path: Path) -> None:
        self.paths, self.files = [path], [iq_pack.G.GGUFFile(path)]
        self.where = {t.name: (self.files[0], t, None, path) for t in self.files[0].tensors}


if not DENSE.is_file():
    split.gguf.GGUFReader = DenseReader
    sys.argv = ["split", "--gguf", str(shard), "--out", str(DENSE)]
    if split.main():
        raise SystemExit("split failed")
layout = iq_pack.expert_layout(Published(shard), DENSE)
if isinstance(layout, str):
    raise SystemExit(layout)
iq_pack.expert_layout = lambda model, src: layout
pack.mkdir(parents=True, exist_ok=True)
qwen4_family.write_uniform_profile(pack / "expert-profile.bin")
sys.argv = ["iq_pack", "--gguf", str(DENSE), "--out", str(pack), "--compat-bf16"]
raise SystemExit(iq_pack.main())
