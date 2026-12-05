"""Read a GGUF header (metadata + tensor table) and summarise tensor bytes.

Stdlib only. Tensor bytes come from the gap between consecutive data offsets
(exact, includes alignment padding) and are cross-checked against the ggml
block-size table where the type is known.

Usage:
    python gguf_tensors.py <file.gguf> [--json out.json] [--meta]
"""

from __future__ import annotations

import argparse
import json
import re
import struct
from collections import defaultdict
from pathlib import Path
from typing import Any, BinaryIO

# ggml type id -> (name, block elements, block bytes)
GGML_TYPES: dict[int, tuple[str, int, int]] = {
    0: ("F32", 1, 4), 1: ("F16", 1, 2), 2: ("Q4_0", 32, 18), 3: ("Q4_1", 32, 20),
    6: ("Q5_0", 32, 22), 7: ("Q5_1", 32, 24), 8: ("Q8_0", 32, 34), 9: ("Q8_1", 32, 36),
    10: ("Q2_K", 256, 84), 11: ("Q3_K", 256, 110), 12: ("Q4_K", 256, 144),
    13: ("Q5_K", 256, 176), 14: ("Q6_K", 256, 210), 15: ("Q8_K", 256, 292),
    16: ("IQ2_XXS", 256, 66), 17: ("IQ2_XS", 256, 74), 18: ("IQ3_XXS", 256, 98),
    19: ("IQ1_S", 256, 50), 20: ("IQ4_NL", 32, 18), 21: ("IQ3_S", 256, 110),
    22: ("IQ2_S", 256, 82), 23: ("IQ4_XS", 256, 136), 24: ("I8", 1, 1), 25: ("I16", 1, 2),
    26: ("I32", 1, 4), 27: ("I64", 1, 8), 28: ("F64", 1, 8), 29: ("IQ1_M", 256, 56),
    30: ("BF16", 1, 2), 34: ("TQ1_0", 256, 54), 35: ("TQ2_0", 256, 66), 39: ("MXFP4", 32, 17),
}

GIB = 1024 ** 3


def _read(f: BinaryIO, fmt: str) -> Any:
    size = struct.calcsize(fmt)
    return struct.unpack("<" + fmt, f.read(size))[0]


def _string(f: BinaryIO) -> str:
    n = _read(f, "Q")
    return f.read(n).decode("utf-8", errors="replace")


_SCALARS = {0: "B", 1: "b", 2: "H", 3: "h", 4: "I", 5: "i", 6: "f", 7: "?", 10: "Q", 11: "q",
            12: "d"}


def _value(f: BinaryIO, vtype: int, keep_arrays: bool) -> Any:
    if vtype in _SCALARS:
        return _read(f, _SCALARS[vtype])
    if vtype == 8:
        return _string(f)
    if vtype == 9:
        etype = _read(f, "I")
        n = _read(f, "Q")
        if etype in _SCALARS and not keep_arrays:
            f.seek(n * struct.calcsize(_SCALARS[etype]), 1)
            return f"<array {n} x type{etype}>"
        items = [_value(f, etype, keep_arrays) for _ in range(n)]
        if not keep_arrays and n > 64:
            return f"<array {n} x type{etype}>"
        return items
    raise ValueError(f"unknown GGUF value type {vtype}")


def read_gguf(path: Path) -> dict[str, Any]:
    with path.open("rb") as f:
        if f.read(4) != b"GGUF":
            raise ValueError("not a GGUF file")
        version = _read(f, "I")
        n_tensors = _read(f, "Q")
        n_kv = _read(f, "Q")
        meta: dict[str, Any] = {}
        for _ in range(n_kv):
            key = _string(f)
            vtype = _read(f, "I")
            meta[key] = _value(f, vtype, keep_arrays=False)
        tensors = []
        for _ in range(n_tensors):
            name = _string(f)
            n_dims = _read(f, "I")
            dims = [_read(f, "Q") for _ in range(n_dims)]
            ttype = _read(f, "I")
            offset = _read(f, "Q")
            tensors.append({"name": name, "dims": dims, "type_id": ttype, "offset": offset})
        alignment = int(meta.get("general.alignment", 32))
        header_end = f.tell()
        data_start = (header_end + alignment - 1) // alignment * alignment
    file_size = path.stat().st_size
    order = sorted(tensors, key=lambda t: t["offset"])
    for i, t in enumerate(order):
        end = order[i + 1]["offset"] if i + 1 < len(order) else file_size - data_start
        t["bytes_on_disk"] = end - t["offset"]
        name, blk, bsz = GGML_TYPES.get(t["type_id"], (f"type{t['type_id']}", 0, 0))
        t["type"] = name
        n_el = 1
        for d in t["dims"]:
            n_el *= d
        t["n_elements"] = n_el
        t["bytes_calc"] = n_el // blk * bsz if blk else None
    return {"version": version, "meta": meta, "tensors": tensors, "data_start": data_start,
            "file_size": file_size}


_LAYER = re.compile(r"^blk\.(\d+)\.")
_EXPERT = re.compile(r"ffn_(gate|up|down|gate_up)_exps")


def summarise(info: dict[str, Any]) -> dict[str, Any]:
    per_layer_expert: dict[int, int] = defaultdict(int)
    per_layer_other: dict[int, int] = defaultdict(int)
    expert_types: dict[int, set[str]] = defaultdict(set)
    global_tensors: dict[str, int] = {}
    by_type: dict[str, int] = defaultdict(int)
    for t in info["tensors"]:
        b = t["bytes_calc"] if t["bytes_calc"] is not None else t["bytes_on_disk"]
        by_type[t["type"]] += b
        m = _LAYER.match(t["name"])
        if m and _EXPERT.search(t["name"]):
            layer = int(m.group(1))
            per_layer_expert[layer] += b
            expert_types[layer].add(f"{t['name'].split('.', 2)[2]}:{t['type']}")
        elif m:
            per_layer_other[int(m.group(1))] += b
        else:
            global_tensors[t["name"]] = b
    total = sum(t["bytes_on_disk"] for t in info["tensors"])
    experts = sum(per_layer_expert.values())
    return {
        "total_tensor_bytes": total,
        "routed_expert_bytes": experts,
        "non_expert_bytes": total - experts,
        "expert_gib_per_layer": {k: round(v / GIB, 4) for k, v in sorted(per_layer_expert.items())},
        "expert_bytes_per_layer": dict(sorted(per_layer_expert.items())),
        "expert_types_per_layer": {k: sorted(v) for k, v in sorted(expert_types.items())},
        "layer_other_gib": {k: round(v / GIB, 4) for k, v in sorted(per_layer_other.items())},
        "global_tensors_gib": {k: round(v / GIB, 4) for k, v in global_tensors.items()},
        "bytes_by_type_gib": {k: round(v / GIB, 3) for k, v in by_type.items()},
    }


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("gguf", type=Path)
    ap.add_argument("--json", type=Path)
    ap.add_argument("--meta", action="store_true", help="print metadata")
    ap.add_argument("--tensors", action="store_true", help="print every tensor")
    args = ap.parse_args()
    info = read_gguf(args.gguf)
    summary = summarise(info)
    if args.meta:
        for k, v in info["meta"].items():
            if not k.startswith("tokenizer.ggml.") or not str(v).startswith("<array"):
                print(f"{k} = {v}")
    if args.tensors:
        for t in info["tensors"]:
            mismatch = "" if t["bytes_calc"] in (None, t["bytes_on_disk"]) else \
                f" (calc {t['bytes_calc']})"
            print(f"{t['name']:48s} {t['type']:8s} {t['dims']} {t['bytes_on_disk']}{mismatch}")
    print(json.dumps({k: v for k, v in summary.items() if k != "expert_bytes_per_layer"},
                     indent=1))
    print(f"tensors={len(info['tensors'])} file={info['file_size']} "
          f"data_start={info['data_start']}")
    if args.json:
        args.json.write_text(json.dumps({"summary": summary, "tensors": info["tensors"],
                                         "meta": {k: str(v) for k, v in info["meta"].items()}},
                                        indent=1), encoding="utf-8")


if __name__ == "__main__":
    main()
