"""Humanoid mapping on skeletons SkinTokens sampled for game characters (no Blender)."""
from __future__ import annotations

import sys
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "orchestrator/visual_workers"))
from humanoid import SkeletonError, map_humanoid, skeleton  # noqa: E402

# Real samples, 2026-12-21: (parent index, x, up) per joint.
# Aldric: no toes, and a strap (joints 10-13) hanging from the spine across the right side.
STRAP = [
    (-1, -0.01, 0.48), (0, -0.01, 0.57), (1, -0.01, 0.67), (2, -0.01, 0.76), (2, 0.07, 0.72),
    (4, 0.15, 0.55), (5, 0.15, 0.41), (2, -0.09, 0.72), (7, -0.17, 0.55), (8, -0.19, 0.41),
    (2, -0.0, 0.62), (10, -0.06, 0.53), (11, -0.17, 0.43), (12, -0.24, 0.35), (0, 0.04, 0.46),
    (14, 0.08, 0.27), (15, 0.1, 0.07), (0, -0.06, 0.46), (17, -0.1, 0.27), (18, -0.1, 0.07),
]
# Ferrant: accepted third sample, then the rejected first one (arms missing at the fork).
FULL = [
    (-1, 0.0, 0.49), (0, 0.0, 0.55), (1, 0.0, 0.63), (2, 0.0, 0.71), (3, 0.0, 0.76),
    (3, 0.04, 0.74), (5, 0.11, 0.73), (6, 0.22, 0.62), (7, 0.32, 0.26), (3, -0.04, 0.74),
    (9, -0.1, 0.73), (10, -0.21, 0.62), (11, -0.31, 0.26), (0, 0.05, 0.46), (13, 0.05, 0.24),
    (14, 0.04, 0.05), (15, 0.04, 0.01), (0, -0.04, 0.46), (17, -0.04, 0.24), (18, -0.03, 0.05),
    (19, -0.03, 0.01),
]
NO_SHOULDERS = [
    (-1, 0.0, 0.58), (0, 0.0, 0.65), (1, 0.0, 0.72), (2, 0.0, 0.77), (2, 0.0, 0.77),
    (4, 0.06, 0.78), (5, 0.18, 0.76), (6, 0.28, 0.81), (2, 0.0, 0.77), (8, -0.06, 0.78),
    (9, -0.17, 0.76), (10, -0.28, 0.81), (0, 0.05, 0.59), (12, 0.05, 0.28), (13, 0.03, 0.05),
    (0, -0.04, 0.59), (15, -0.04, 0.28), (16, -0.02, 0.05),
]


def bones(rows):
    return skeleton([(x, 0.0, up) for _, x, up in rows], [parent for parent, _, _ in rows])


@pytest.mark.parametrize("rows, roles", [(STRAP, 16), (FULL, 21)])
def test_real_humanoids_map_left_and_right_to_their_sides(rows, roles):
    joints = bones(rows)
    mapping = map_humanoid(joints)
    assert len(mapping) == roles
    heads = {bone.name: bone.head for bone in joints}
    at = lambda role: heads[mapping[role]]
    for part in ("UpLeg", "Leg", "Foot", "Arm", "ForeArm", "Hand"):
        assert at(f"Left{part}").x > at(f"Right{part}").x
    assert at("Head").z > at("Hips").z > at("LeftFoot").z


def test_a_strap_reaching_further_than_the_arms_is_no_arm():
    mapping = map_humanoid(bones(STRAP))
    assert (mapping["LeftArm"], mapping["RightArm"]) == ("bone_4", "bone_7")


def test_unusable_samples_are_refused():
    with pytest.raises(SkeletonError, match="shoulder"):
        map_humanoid(bones(NO_SHOULDERS))
    with pytest.raises(SkeletonError, match="one pelvis root"):
        map_humanoid(bones([(-1, 0, 0), (-1, 0, 1)]))
    with pytest.raises(SkeletonError, match="height"):
        map_humanoid(bones([(-1, 0, 0), (0, 1, 0)]))
