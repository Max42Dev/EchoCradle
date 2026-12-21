"""Conservative topology-based humanoid mapping and world-rest-delta BVH retarget.

Reject unexpected topology rather than silently assign arbitrary bone names. A
skeleton that cannot be mapped (``SkeletonError``) exits with ``SKELETON_EXIT``, so the
orchestrator can rig the character again with another seed; other failures exit 1.
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

#: Exit code for a learned skeleton that is not a mappable humanoid.
SKELETON_EXIT = 3


class SkeletonError(RuntimeError):
    """The rig is not a humanoid this mapping accepts (another rig sample may be)."""


def main() -> None:
    import bpy
    from mathutils import Matrix, Vector

    parser = argparse.ArgumentParser()
    parser.add_argument("--character", type=Path, required=True)
    parser.add_argument("--motion", type=Path)
    parser.add_argument("--motion-set", type=Path)
    parser.add_argument("--asset-id", default="courier_mira_walk")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--bvh-addon", type=Path)
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else None)
    if args.bvh_addon and not hasattr(bpy.ops.import_anim, "bvh"):
        sys.path.insert(0, str(args.bvh_addon))
        import io_anim_bvh

        io_anim_bvh.register()
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.gltf(filepath=str(args.character))
    target = next(o for o in bpy.context.scene.objects if o.type == "ARMATURE")
    meshes = [o for o in bpy.context.scene.objects if o.type == "MESH"]
    target.animation_data_clear()
    roots = [b for b in target.data.bones if b.parent is None]
    if len(roots) != 1:
        raise SkeletonError("Expected one pelvis root bone")
    pelvis = roots[0]
    world = lambda b: target.matrix_world @ b.head_local
    upper, lower = body_branches(target, pelvis, world)
    mapping = {"Hips": pelvis.name}

    def chain(bone: object, count: int) -> list:
        result = [bone]
        for _ in range(count - 1):
            if len(result[-1].children) != 1:
                raise SkeletonError("Ambiguous anatomical limb chain")
            result.append(result[-1].children[0])
        return result

    def limb(bone: object, most: int) -> list:
        """The unbranched chain from ``bone``, at most ``most`` bones."""
        result = [bone]
        while len(result) < most and len(result[-1].children) == 1:
            result.append(result[-1].children[0])
        return result

    # Use body-local X after export, not source generic bone numbering. A leg without a
    # toe bone maps thigh, shin and foot only.
    for leg in lower:
        side = "Left" if world(leg).x > world(pelvis).x else "Right"
        for role, bone in zip(("UpLeg", "Leg", "Foot", "Toe"), limb(leg, 4)):
            mapping[side + role] = bone.name
    # The fork (neck and shoulders) is Spine2; a short spine leaves Spine1 (or Spine) out.
    spine = upper
    roles = {1: ("Spine2",), 2: ("Spine", "Spine2")}.get(len(spine), ("Spine", "Spine1"))
    for role, bone in zip(roles, spine):
        mapping[role] = bone.name
    mapping["Spine2"] = spine[-1].name
    fork = spine[-1]
    neck, shoulders = upper_branches(fork, world)
    # A one-bone neck branch is the head alone (no neck bone): it takes the Head role.
    roles = ("Neck", "Head") if len(neck.children) == 1 else ("Head",)
    for role, bone in zip(roles, chain(neck, len(roles))):
        mapping[role] = bone.name
    for shoulder in shoulders:
        side = "Left" if world(shoulder).x > world(fork).x else "Right"
        # Three bones are arm, forearm and hand (no shoulder bone); four add the shoulder.
        bones = limb(shoulder, 4)
        roles = ("Shoulder", "Arm", "ForeArm", "Hand")[4 - len(bones):]
        for role, bone in zip(roles, bones):
            mapping[side + role] = bone.name
    if len(set(mapping.values())) != len(mapping):
        raise SkeletonError("Anatomical mapping is not one-to-one")
    if (args.motion is None) == (args.motion_set is None):
        raise ValueError("Supply exactly one of --motion and --motion-set")
    for action in list(bpy.data.actions):
        bpy.data.actions.remove(action)
    target.animation_data_create()
    clips = json.loads(args.motion_set.read_text()) if args.motion_set else [
        {"id": "MoMask_Walk_Forward", "bvh": str(args.motion), "root_motion": "travel"}]
    reports = []
    for clip in clips:
        reports.append(retarget_clip(target, mapping, clip))
    target.animation_data.action = None
    bpy.context.scene.frame_set(1)
    for bone in target.pose.bones:
        bone.matrix_basis = Matrix.Identity(4)
    bpy.context.view_layer.update()
    args.output.mkdir(parents=True, exist_ok=True)
    bpy.ops.object.select_all(action="DESELECT")
    for obj in meshes + [target]:
        obj.select_set(True)
    bpy.ops.export_scene.gltf(filepath=str(args.output / f"SK_{args.asset_id}.glb"),
                              export_format="GLB", use_selection=True,
                              export_animation_mode="NLA_TRACKS")
    bpy.ops.export_scene.fbx(filepath=str(args.output / f"SK_{args.asset_id}.fbx"),
                             use_selection=True, add_leaf_bones=False,
                             axis_forward="-Z", axis_up="Y", bake_anim_use_all_actions=False)
    report = {"mapping": mapping, "clips": reports, "fps": 20,
              "method": "world_rest_rotation_delta",
              "contact_loop_quality": "not_verified", "status": "retarget_candidate"}
    (args.output / "retarget_report.json").write_text(json.dumps(report, indent=2))
    bpy.ops.wm.save_as_mainfile(filepath=str(args.output / f"{args.asset_id}.blend"))
    print(json.dumps(report))


def body_branches(target: object, pelvis: object, world) -> tuple[list, list]:
    """The spine branch and the two leg branches below the pelvis.

    Learned rigs vary run to run: hip bones (zero-length or slightly offset) may sit
    between pelvis and legs, the pelvis may reach the spine-and-legs fork through a
    short unbranched chain, the spine may have two or more bones before the neck and
    shoulder fork, and extra branches grow (tails, coat tails, clothing). Returns the
    spine bones from the pelvis up to the fork (the fork last) and the first bone
    (thigh) of the left and right leg. A leg is an unbranched chain of at least three
    bones (thigh, shin, foot, and a toe when the chain has four or more) outside the
    spine that reaches the ground; per side the lowest one is used. Everything else stays unmapped and follows its parent.
    """
    bones = list(target.data.bones)
    height = max(world(b).z for b in bones) - min(world(b).z for b in bones)
    if height <= 0:
        raise SkeletonError("Degenerate skeleton height")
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


def upper_branches(fork: object, world) -> tuple:
    """Neck and the two shoulders at the upper spine.

    The neck is the branch reaching highest (neck and head, or a head bone alone);
    each side's shoulder is the branch with at least three bones (arm, forearm, hand,
    plus a shoulder bone when there are four) before it first branches (learned
    fingers may branch below the hand) that stays on its side of the spine. Extra
    branches (clothing, a held weapon crossing the body) stay unmapped.
    """
    def length(bone) -> int:
        count = 1
        while len(bone.children) == 1:
            bone = bone.children[0]
            count += 1
        return count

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

    def one_side(bone) -> bool:
        # Bones within 2 cm of the spine's plane (a shoulder bone's root) count for no side.
        offsets = [world(b).x - world(fork).x for b in bones(bone)]
        return len({offset > 0 for offset in offsets if abs(offset) > 0.02}) == 1

    arms = [b for b in fork.children if b != neck and length(b) >= 3 and one_side(b)]
    left = [b for b in arms if world(b).x > world(fork).x]
    right = [b for b in arms if world(b).x < world(fork).x]
    if not left or not right:
        raise SkeletonError("Expected upper spine with neck and two shoulder branches")
    # The arm reaching furthest sideways from the spine on each side.
    widest = lambda group: max(group, key=lambda b: max(
        abs(world(x).x - world(fork).x) for x in [b, *b.children_recursive]))
    return neck, [widest(left), widest(right)]


def retarget_clip(target: object, mapping: dict, clip: dict) -> dict:
    import bpy
    from mathutils import Matrix

    target.animation_data.action = None
    for track in target.animation_data.nla_tracks:
        track.mute = True
    for bone in target.pose.bones:
        bone.matrix_basis = Matrix.Identity(4)
    bpy.context.view_layer.update()
    bpy.ops.import_anim.bvh(filepath=clip["bvh"], axis_forward="-Z", axis_up="Y",
                            use_fps_scale=False, update_scene_fps=True)
    source = bpy.context.object
    missing = set(mapping) - set(source.data.bones.keys())
    if missing:
        raise RuntimeError(f"Source BVH roles missing: {missing}")
    scene = bpy.context.scene
    scene.render.fps = 20
    start, end = (int(x) for x in source.animation_data.action.frame_range)
    scene.frame_start, scene.frame_end = start, end
    target_rest = {role: target.matrix_world @ target.data.bones[name].matrix_local
                   for role, name in mapping.items()}
    source_rest = {role: source.matrix_world @ source.data.bones[role].matrix_local
                   for role in mapping}
    order = sorted(mapping, key=lambda role: len(target.data.bones[mapping[role]].parent_recursive))
    world = lambda bone: target.matrix_world @ bone.head_local
    source_height = max(b.head_local.z for b in source.data.bones) - min(
        b.head_local.z for b in source.data.bones)
    target_height = max(world(b).z for b in target.data.bones) - min(
        world(b).z for b in target.data.bones)
    if source_height <= 0 or target_height <= 0:
        raise SkeletonError("Degenerate retarget skeleton height")
    ratio = target_height / source_height
    scene.frame_set(start)
    initial_root = (source.matrix_world @ source.pose.bones["Hips"].matrix).translation.copy()
    for frame in range(start, end + 1):
        scene.frame_set(frame)
        for role in order:
            name = mapping[role]
            src_pose = source.matrix_world @ source.pose.bones[role].matrix
            delta = src_pose.to_quaternion() @ source_rest[role].to_quaternion().inverted()
            desired = (delta @ target_rest[role].to_quaternion()).to_matrix().to_4x4()
            desired.translation = target_rest[role].translation
            if role == "Hips":
                travel = (src_pose.translation - initial_root) * ratio
                if clip["root_motion"] == "in_place":
                    travel.x = travel.y = 0
                desired.translation += travel
            else:
                parent = target.data.bones[name].parent
                parent_rest = target.matrix_world @ parent.matrix_local
                parent_pose = target.matrix_world @ target.pose.bones[parent.name].matrix
                desired.translation = parent_pose @ parent_rest.inverted() @ desired.translation
            target.pose.bones[name].matrix = target.matrix_world.inverted() @ desired
            bpy.context.view_layer.update()
            bone = target.pose.bones[name]
            bone.rotation_mode = "QUATERNION"
            bone.scale = (1, 1, 1)
            if role != "Hips":
                bone.location = (0, 0, 0)
            bone.keyframe_insert("rotation_quaternion", frame=frame)
            bone.keyframe_insert("location", frame=frame)
    action = target.animation_data.action
    action.name = clip["id"]
    track = target.animation_data.nla_tracks.new()
    track.name = clip["id"]
    strip = track.strips.new(clip["id"], start, action)
    strip.action_slot = target.animation_data.action_slot
    target.animation_data.action = None
    source_action = source.animation_data.action
    bpy.data.objects.remove(source, do_unlink=True)
    bpy.data.actions.remove(source_action)
    for item in target.animation_data.nla_tracks:
        item.mute = False
    return {"id": clip["id"], "frames": end - start + 1, "fps": 20,
            "scale_ratio": ratio, "root_motion": clip["root_motion"],
            "loop": clip.get("loop", False), "loop_contact_quality": "not_verified"}


if __name__ == "__main__":
    try:
        main()
    except SkeletonError as error:
        print(f"Unusable skeleton: {error}", file=sys.stderr)
        sys.exit(SKELETON_EXIT)