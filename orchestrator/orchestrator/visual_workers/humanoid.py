"""Anatomy of a learned humanoid skeleton: which bone plays which motion role.

Standard library only, because two interpreters share it: the rig worker (PyTorch)
keeps sampling until a skeleton maps, and Blender's retarget step maps the exported
rig. Bones are any objects with ``name``, ``parent``, ``children`` and
``children_recursive`` (Blender's bones, or ``skeleton`` here); ``world(bone)`` returns
the head position with ``x`` (the character's left is positive) and ``z`` (up).
"""
from __future__ import annotations

from collections.abc import Callable, Iterable, Sequence
from dataclasses import dataclass, field
from typing import Any, NamedTuple

World = Callable[[Any], Any]


class SkeletonError(RuntimeError):
    """The rig is not a humanoid this mapping accepts (another rig sample may be)."""


class Point(NamedTuple):
    x: float
    y: float
    z: float


@dataclass(eq=False)
class Bone:
    name: str
    head: Point
    parent: Bone | None = None
    children: list[Bone] = field(default_factory=list)

    @property
    def children_recursive(self) -> list[Bone]:
        return [b for child in self.children for b in (child, *child.children_recursive)]


def skeleton(heads: Iterable[Sequence[float]], parents: Iterable[int | None]) -> list[Bone]:
    """Bones from joint positions (Z up) and parent indices (``None`` or -1: a root)."""
    bones = [Bone(f"bone_{i}", Point(*map(float, head))) for i, head in enumerate(heads)]
    for bone, parent in zip(bones, parents, strict=True):
        if parent is not None and parent >= 0:
            bone.parent = bones[parent]
            bones[parent].children.append(bone)
    return bones


def map_humanoid(bones: Iterable[Any], world: World = lambda bone: bone.head) -> dict[str, str]:
    """Motion role -> bone name; raises ``SkeletonError`` for any other topology."""
    bones = list(bones)
    roots = [b for b in bones if b.parent is None]
    if len(roots) != 1:
        raise SkeletonError("Expected one pelvis root bone")
    pelvis = roots[0]
    height = max(world(b).z for b in bones) - min(world(b).z for b in bones)
    if height <= 0:
        raise SkeletonError("Degenerate skeleton height")
    spine, legs = _body_branches(pelvis, world, height)
    mapping = {"Hips": pelvis.name}

    def chain(bone: Any, count: int) -> list:
        result = [bone]
        for _ in range(count - 1):
            if len(result[-1].children) != 1:
                raise SkeletonError("Ambiguous anatomical limb chain")
            result.append(result[-1].children[0])
        return result

    def limb(bone: Any, most: int) -> list:
        """The unbranched chain from ``bone``, at most ``most`` bones."""
        result = [bone]
        while len(result) < most and len(result[-1].children) == 1:
            result.append(result[-1].children[0])
        return result

    # Use body-local X after export, not source generic bone numbering. A leg without a
    # toe bone maps thigh, shin and foot only.
    for leg in legs:
        side = "Left" if world(leg).x > world(pelvis).x else "Right"
        for role, bone in zip(("UpLeg", "Leg", "Foot", "Toe"), limb(leg, 4)):
            mapping[side + role] = bone.name
    # The fork (neck and shoulders) is Spine2; a short spine leaves Spine1 (or Spine) out.
    roles = {1: ("Spine2",), 2: ("Spine", "Spine2")}.get(len(spine), ("Spine", "Spine1"))
    for role, bone in zip(roles, spine):
        mapping[role] = bone.name
    mapping["Spine2"] = spine[-1].name
    fork = spine[-1]
    neck, shoulders = _upper_branches(fork, world, height)
    # A one-bone neck branch is the head alone (no neck bone): it takes the Head role.
    roles = ("Neck", "Head") if len(neck.children) == 1 else ("Head",)
    for role, bone in zip(roles, chain(neck, len(roles))):
        mapping[role] = bone.name
    for shoulder in shoulders:
        side = "Left" if world(shoulder).x > world(fork).x else "Right"
        # Three bones are arm, forearm and hand (no shoulder bone); four add the shoulder.
        arm = limb(shoulder, 4)
        roles = ("Shoulder", "Arm", "ForeArm", "Hand")[4 - len(arm):]
        for role, bone in zip(roles, arm):
            mapping[side + role] = bone.name
    if len(set(mapping.values())) != len(mapping):
        raise SkeletonError("Anatomical mapping is not one-to-one")
    return mapping


def _body_branches(pelvis: Any, world: World, height: float) -> tuple[list, list]:
    """The spine branch and the two leg branches below the pelvis.

    Learned rigs vary run to run: hip bones (zero-length or slightly offset) may sit
    between pelvis and legs, the pelvis may reach the spine-and-legs fork through a
    short unbranched chain, the spine may have two or more bones before the neck and
    shoulder fork, and extra branches grow (tails, coat tails, clothing). Returns the
    spine bones from the pelvis up to the fork (the fork last) and the first bone
    (thigh) of the left and right leg. A leg is an unbranched chain of at least three
    bones (thigh, shin, foot, and a toe when the chain has four or more) outside the
    spine that reaches the ground; per side the lowest one is used. Everything else
    stays unmapped and follows its parent.
    """
    tolerance = 0.02 * height
    origin = world(pelvis)

    def reach(bone, pick):
        return pick([world(b).z for b in [bone, *bone.children_recursive]])

    def run(bone) -> list:
        chain = [bone]
        while len(chain[-1].children) == 1:
            chain.append(chain[-1].children[0])
        return chain

    hub = pelvis  # Where spine and legs branch: the pelvis or the end of its single chain.
    while len(hub.children) == 1:
        hub = hub.children[0]
    if not hub.children:
        raise SkeletonError("Cannot find a spine above the pelvis")
    spine = max(hub.children, key=lambda b: reach(b, max))
    if reach(spine, max) <= origin.z + 0.1 * height:
        raise SkeletonError("Cannot find a spine above the pelvis")
    spine_chain = run(spine)
    if len(spine_chain[-1].children) < 3:
        raise SkeletonError("Expected upper spine with neck and two shoulder branches")
    in_spine = {spine, *spine.children_recursive}
    side = lambda b: world(b).x - origin.x
    legs = []
    for bone in hub.children_recursive:
        if bone in in_spine or (bone.parent is not hub and len(bone.parent.children) == 1):
            continue  # Only chain starts: a child of the hub or of a branching bone.
        chain = run(bone)
        if len(chain) < 3 or reach(bone, min) >= origin.z - 0.25 * height:
            continue
        # The last four bones are thigh, shin, foot, toe; three are thigh, shin, foot.
        thigh = chain[-4] if len(chain) >= 4 else chain[0]
        if abs(side(thigh)) > tolerance:
            legs.append(thigh)
    left = [b for b in legs if side(b) > 0]
    right = [b for b in legs if side(b) < 0]
    if not left or not right:
        raise SkeletonError("Cannot distinguish spine and two legs from rest positions")
    lowest = lambda group: min(group, key=lambda b: reach(b, min))
    return spine_chain, [lowest(left), lowest(right)]


def _upper_branches(fork: Any, world: World, height: float) -> tuple[Any, list]:
    """Neck and the two shoulders at the upper spine.

    The neck is the branch reaching highest (neck and head, or a head bone alone). An
    arm is a branch with at least three bones (arm, forearm, hand, plus a shoulder bone
    when there are four) before it first branches (learned fingers may branch below the
    hand) that stays on one side of the spine. Among several (clothing, a strap, a held
    weapon) the left and right branch that mirror each other best are the arms; the
    others stay unmapped.
    """
    def reach(bone):
        return max(world(b).z for b in [bone, *bone.children_recursive])

    if not fork.children:
        raise SkeletonError("Expected upper spine with neck and two shoulder branches")
    neck = max(fork.children, key=reach)
    if reach(neck) <= world(fork).z:
        raise SkeletonError("Expected a neck and head chain")

    def bones(bone) -> list:
        result = [bone]
        while len(result[-1].children) == 1:
            result.append(result[-1].children[0])
        return result

    def side(bone) -> int:
        """1 left, -1 right, 0 both. Bones close to the spine's plane (a shoulder bone's
        root) count for no side."""
        offsets = [world(b).x - world(fork).x for b in bones(bone)]
        signs = {1 if offset > 0 else -1 for offset in offsets if abs(offset) > 0.012 * height}
        return signs.pop() if len(signs) == 1 else 0

    def mismatch(pair) -> float:
        """How far the first three bones of a left and a right branch are from mirroring."""
        return sum(abs(world(l).x + world(r).x - 2 * world(fork).x)
                   + abs(world(l).z - world(r).z)
                   for l, r in zip(bones(pair[0])[:3], bones(pair[1])[:3]))

    arms = [b for b in fork.children if b != neck and len(bones(b)) >= 3]
    pairs = [(left, right) for left in arms if side(left) == 1
             for right in arms if side(right) == -1]
    if not pairs:
        raise SkeletonError("Expected upper spine with neck and two shoulder branches")
    return neck, list(min(pairs, key=mismatch))
