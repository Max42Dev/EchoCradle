"""Humanoid mapping on learned SkinTokens rigs seen on game characters (no Blender).

Bone heads are the rig_inspection.json values of real runs, in the rigged GLB's import
coordinates (up = -y); they are turned Z-up here as inspect_render does.
"""
from __future__ import annotations

import sys
import types
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
from retarget_motion import body_branches, upper_branches  # noqa: E402


class Vec:
    def __init__(self, x: float, y: float, z: float) -> None:
        self.x, self.y, self.z = x, y, z

    def __sub__(self, other: "Vec") -> "Vec":
        return Vec(self.x - other.x, self.y - other.y, self.z - other.z)

    @property
    def length(self) -> float:
        return (self.x ** 2 + self.y ** 2 + self.z ** 2) ** 0.5


class Bone:
    def __init__(self, name: str, head: Vec) -> None:
        self.name, self.head, self.children, self.parent = name, head, [], None

    @property
    def children_recursive(self) -> list:
        out = []
        for child in self.children:
            out += [child, *child.children_recursive]
        return out


class Rig:
    def __init__(self, rows: list[tuple[str, str | None, tuple[float, float, float]]]) -> None:
        self.bones = {}
        for name, parent, (x, y, z) in rows:
            self.bones[name] = Bone(name, Vec(x, -z, -y))  # glTF-import (up=-y) -> Z-up
            if parent:
                self.bones[parent].children.append(self.bones[name])
                self.bones[name].parent = self.bones[parent]
        self.data = types.SimpleNamespace(bones=list(self.bones.values()))
        self.root = self.bones[rows[0][0]]


def world(bone: Bone) -> Vec:
    return bone.head


# Marsh keeper, run 1: hub bones between pelvis and legs, plus a tail/coat-tail branch.
MARSH_TAIL = [
    ("b0", None, (-0.01, -0.51, -0.15)), ("b1", "b0", (-0.01, -0.58, -0.15)),
    ("b2", "b1", (-0.01, -0.65, -0.14)), ("b3", "b2", (-0.01, -0.72, -0.12)),
    ("b4", "b3", (-0.01, -0.79, -0.09)), ("b5", "b4", (-0.01, -0.87, -0.11)),
    ("b6", "b5", (-0.01, -0.92, -0.11)),
    ("b7", "b3", (-0.05, -0.76, -0.1)), ("b8", "b7", (-0.1, -0.73, -0.09)),
    ("b9", "b8", (-0.13, -0.58, -0.1)), ("b10", "b9", (-0.16, -0.49, -0.14)),
    ("b11", "b3", (0.02, -0.76, -0.1)), ("b12", "b11", (0.08, -0.73, -0.09)),
    ("b13", "b12", (0.11, -0.58, -0.1)), ("b14", "b13", (0.13, -0.49, -0.14)),
    ("b15", "b0", (-0.01, -0.51, -0.15)), ("b16", "b15", (-0.01, -0.51, -0.15)),
    ("b17", "b16", (-0.06, -0.54, -0.15)), ("b18", "b17", (-0.08, -0.3, -0.13)),
    ("b19", "b18", (-0.1, -0.07, -0.06)), ("b20", "b19", (-0.13, -0.03, -0.12)),
    ("b21", "b16", (0.03, -0.54, -0.15)), ("b22", "b21", (0.06, -0.3, -0.13)),
    ("b23", "b22", (0.07, -0.07, -0.06)), ("b24", "b23", (0.1, -0.03, -0.12)),
    ("b25", "b16", (-0.01, -0.56, -0.07)), ("b26", "b25", (-0.01, -0.43, 0.03)),
    ("b27", "b26", (-0.01, -0.28, 0.1)), ("b28", "b27", (-0.01, -0.13, 0.18)),
]

# Marsh keeper, run 2: two childless chest bones next to neck and shoulders.
MARSH_CHEST = [
    ("b0", None, (-0.01, -0.5, -0.15)), ("b1", "b0", (-0.01, -0.56, -0.15)),
    ("b2", "b1", (-0.01, -0.62, -0.14)), ("b3", "b2", (-0.01, -0.69, -0.12)),
    ("b4", "b3", (-0.01, -0.76, -0.09)), ("b5", "b4", (-0.01, -0.83, -0.1)),
    ("b6", "b5", (-0.01, -0.88, -0.1)), ("b7", "b6", (-0.01, -0.92, -0.11)),
    ("b8", "b3", (-0.05, -0.75, -0.11)), ("b9", "b8", (-0.12, -0.72, -0.1)),
    ("b10", "b9", (-0.14, -0.57, -0.1)), ("b11", "b10", (-0.16, -0.49, -0.13)),
    ("b12", "b3", (0.02, -0.75, -0.11)), ("b13", "b12", (0.09, -0.72, -0.1)),
    ("b14", "b13", (0.12, -0.57, -0.1)), ("b15", "b14", (0.13, -0.49, -0.13)),
    ("b16", "b3", (-0.05, -0.69, -0.07)), ("b17", "b3", (0.03, -0.69, -0.07)),
    ("b18", "b0", (-0.01, -0.5, -0.15)), ("b19", "b18", (-0.01, -0.5, -0.15)),
    ("b20", "b19", (-0.06, -0.53, -0.15)), ("b21", "b20", (-0.08, -0.3, -0.13)),
    ("b22", "b21", (-0.09, -0.19, -0.04)), ("b23", "b22", (-0.13, -0.04, -0.08)),
    ("b24", "b19", (0.03, -0.53, -0.15)), ("b25", "b24", (0.06, -0.3, -0.13)),
    ("b26", "b25", (0.06, -0.19, -0.04)), ("b27", "b26", (0.09, -0.04, -0.08)),
]

# Wandering tinkerer (player): three learned fingers under each hand.
TINKERER_FINGERS = [
    ("b0", None, (-0.09, -0.54, -0.11)), ("b1", "b0", (-0.09, -0.59, -0.11)),
    ("b2", "b1", (-0.09, -0.65, -0.1)), ("b3", "b2", (-0.09, -0.72, -0.1)),
    ("b4", "b3", (-0.09, -0.79, -0.1)), ("b5", "b4", (-0.09, -0.83, -0.1)),
    ("b6", "b3", (-0.06, -0.78, -0.08)), ("b7", "b6", (0.01, -0.74, -0.05)),
    ("b8", "b7", (0.03, -0.58, -0.02)), ("b9", "b8", (0.06, -0.46, -0.03)),
    ("b10", "b9", (0.06, -0.44, -0.05)), ("b11", "b10", (0.06, -0.43, -0.07)),
    ("b13", "b9", (0.1, -0.4, -0.06)), ("b14", "b13", (0.09, -0.39, -0.06)),
    ("b16", "b9", (0.08, -0.41, -0.03)), ("b17", "b16", (0.09, -0.39, -0.02)),
    ("b19", "b3", (-0.12, -0.78, -0.1)), ("b20", "b19", (-0.19, -0.74, -0.1)),
    ("b21", "b20", (-0.24, -0.58, -0.08)), ("b22", "b21", (-0.28, -0.46, -0.09)),
    ("b23", "b22", (-0.28, -0.44, -0.1)), ("b26", "b22", (-0.31, -0.4, -0.11)),
    ("b29", "b22", (-0.31, -0.4, -0.07)),
    ("b32", "b0", (-0.03, -0.51, -0.1)), ("b33", "b32", (-0.02, -0.28, -0.08)),
    ("b34", "b33", (-0.01, -0.06, -0.06)), ("b35", "b34", (0.04, -0.0, -0.13)),
    ("b36", "b0", (-0.15, -0.51, -0.12)), ("b37", "b36", (-0.17, -0.28, -0.1)),
    ("b38", "b37", (-0.21, -0.06, -0.07)), ("b39", "b38", (-0.24, -0.0, -0.16)),
]


# Wandering tinkerer, another run of the same seed: a two-bone spine, an offset hip bone
# carrying both legs, five fingers and an accessory bone under one hand.
TINKERER_SHORT_SPINE = [
    ("b0", None, (-0.09, -0.55, -0.12)), ("b1", "b0", (-0.09, -0.69, -0.11)),
    ("b2", "b1", (-0.09, -0.8, -0.08)), ("b3", "b2", (-0.09, -0.85, -0.1)),
    ("b4", "b3", (-0.09, -0.94, -0.1)),
    ("b5", "b2", (-0.13, -0.78, -0.07)), ("b6", "b5", (-0.21, -0.75, -0.08)),
    ("b7", "b6", (-0.24, -0.58, -0.07)), ("b8", "b7", (-0.28, -0.46, -0.08)),
    ("b9", "b8", (-0.27, -0.44, -0.11)), ("b10", "b9", (-0.27, -0.4, -0.12)),
    ("b11", "b8", (-0.31, -0.4, -0.1)), ("b12", "b11", (-0.3, -0.37, -0.09)),
    ("b13", "b8", (-0.31, -0.4, -0.08)), ("b14", "b13", (-0.31, -0.37, -0.07)),
    ("b19", "b8", (-0.32, -0.11, -0.0)),
    ("b20", "b2", (-0.05, -0.78, -0.06)), ("b21", "b20", (0.02, -0.75, -0.03)),
    ("b22", "b21", (0.03, -0.58, -0.01)), ("b23", "b22", (0.07, -0.46, -0.03)),
    ("b24", "b23", (0.07, -0.44, -0.06)), ("b25", "b24", (0.06, -0.4, -0.07)),
    ("b26", "b23", (0.1, -0.4, -0.05)), ("b27", "b26", (0.08, -0.37, -0.06)),
    ("b34", "b0", (-0.09, -0.51, -0.12)),
    ("b35", "b34", (-0.14, -0.47, -0.12)), ("b36", "b35", (-0.18, -0.26, -0.1)),
    ("b37", "b36", (-0.22, -0.07, -0.06)), ("b38", "b37", (-0.23, -0.01, -0.13)),
    ("b39", "b34", (-0.03, -0.47, -0.1)), ("b40", "b39", (-0.02, -0.26, -0.08)),
    ("b41", "b40", (-0.01, -0.07, -0.04)), ("b42", "b41", (0.03, -0.01, -0.1)),
]


@pytest.mark.parametrize("rows, spine, legs, neck, shoulders", [
    (MARSH_TAIL, ["b1", "b2", "b3"], {"b17", "b21"}, "b4", {"b7", "b11"}),
    (MARSH_CHEST, ["b1", "b2", "b3"], {"b20", "b24"}, "b4", {"b8", "b12"}),
    (TINKERER_FINGERS, ["b1", "b2", "b3"], {"b32", "b36"}, "b4", {"b6", "b19"}),
    (TINKERER_SHORT_SPINE, ["b1", "b2"], {"b35", "b39"}, "b3", {"b5", "b20"}),
])
def test_learned_rigs_map_to_one_humanoid(rows, spine, legs, neck, shoulders) -> None:
    rig = Rig(rows)
    upper, lower = body_branches(rig, rig.root, world)
    assert [b.name for b in upper] == spine
    assert {b.name for b in lower} == legs
    fork = upper[-1]
    found_neck, found_shoulders = upper_branches(fork, world)
    assert found_neck.name == neck
    assert {b.name for b in found_shoulders} == shoulders


def test_a_body_without_two_legs_is_refused() -> None:
    # A serpent-like rig: one chain down the body, nothing to stand on.
    rows = [("b0", None, (0.0, -0.5, 0.0)), ("b1", "b0", (0.0, -0.7, 0.0)),
            ("b2", "b1", (0.0, -0.9, 0.0)), ("b3", "b0", (0.0, -0.2, 0.1)),
            ("b4", "b3", (0.0, 0.0, 0.2))]
    rig = Rig(rows)
    with pytest.raises(RuntimeError):
        body_branches(rig, rig.root, world)
