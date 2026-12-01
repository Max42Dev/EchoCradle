"""Blender script: a normalised scene-contract character -> the rig chain's input.

The learned rig chain (SkinTokens -> inspect_render -> MoMask -> retarget) is proven on
TripoSR output: Z-up geometry written into glTF coordinates, with vertex colours (the
texture bake reads them). Scene-contract meshes (TripoSG/TRELLIS) are glTF Y-up and
carry a UV texture instead. This bridge samples the base-colour texture into a vertex
colour attribute and exports the geometry Z-up, so the rest of the chain runs unchanged
(``--source-up triposr-z``). Fine texture detail can be lost: the chain re-bakes the
albedo from these colours, as experiment 0112 did for TRELLIS2.

Run: blender --background --factory-startup --python character_bridge.py -- \
     --input contract.glb --output bridged.glb
"""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

import bpy


def base_color_image(material):
    if material is None or not material.use_nodes:
        return None
    for node in material.node_tree.nodes:
        if node.type != "BSDF_PRINCIPLED":
            continue
        links = node.inputs["Base Color"].links
        if links and links[0].from_node.type == "TEX_IMAGE":
            return links[0].from_node.image
    return None


def sample_into_colors(obj) -> None:
    mesh = obj.data
    if not mesh.uv_layers:
        raise RuntimeError(f"{obj.name}: no UV layer to sample the texture from")
    uv = mesh.uv_layers.active.data
    images = [base_color_image(slot.material) for slot in obj.material_slots]
    pixels = {}
    for image in images:
        if image is not None and image.name not in pixels:
            width, height = image.size
            if width <= 0 or height <= 0:
                raise RuntimeError(f"{image.name}: empty texture")
            pixels[image.name] = (width, height, list(image.pixels[:]))
    if not pixels:
        raise RuntimeError(f"{obj.name}: no base-colour texture")
    # Corner colours keep texture seams; the exporter writes them as COLOR_0.
    colors = mesh.color_attributes.new("Col", "BYTE_COLOR", "CORNER")
    for polygon in mesh.polygons:
        image = images[polygon.material_index] if polygon.material_index < len(images) else None
        if image is None:
            image = next(i for i in images if i is not None)
        width, height, data = pixels[image.name]
        for loop in polygon.loop_indices:
            u, v = uv[loop].uv
            x = min(width - 1, max(0, int((u % 1.0) * width)))
            y = min(height - 1, max(0, int((v % 1.0) * height)))
            offset = (y * width + x) * 4
            # 8-bit textures store sRGB values: assign them as sRGB.
            colors.data[loop].color_srgb = (data[offset], data[offset + 1], data[offset + 2], 1.0)
    mesh.color_attributes.active_color = colors


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:])
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.gltf(filepath=str(args.input))
    meshes = [o for o in bpy.context.scene.objects if o.type == "MESH"]
    if not meshes:
        raise RuntimeError("Contract GLB has no mesh")
    for obj in meshes:
        sample_into_colors(obj)
        world = obj.matrix_world.copy()
        obj.parent = None
        obj.matrix_world = world
    for obj in list(bpy.context.scene.objects):
        if obj.type != "MESH":
            bpy.data.objects.remove(obj, do_unlink=True)
    bpy.ops.object.select_all(action="DESELECT")
    for obj in meshes:
        obj.select_set(True)
    bpy.context.view_layer.objects.active = meshes[0]
    if len(meshes) > 1:
        bpy.ops.object.join()
    bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)
    character = bpy.context.view_layer.objects.active
    character.data.materials.clear()
    # Blender is Z-up; export_yup=False writes Z-up into glTF axes, like TripoSR.
    options = dict(filepath=str(args.output), export_format="GLB", use_selection=True,
                   export_yup=False, export_materials="NONE", export_animations=False)
    try:
        bpy.ops.export_scene.gltf(**options, export_vertex_color="ACTIVE")
    except TypeError:
        bpy.ops.export_scene.gltf(**options, export_colors=True)
    if not args.output.is_file() or not args.output.stat().st_size:
        raise RuntimeError("Bridge export produced no GLB")


if __name__ == "__main__":
    main()
