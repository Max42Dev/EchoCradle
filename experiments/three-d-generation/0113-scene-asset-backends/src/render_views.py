"""Headless Blender turntable for a contract GLB (Y-up, base 0, longest side 1).

blender --background --factory-startup --python render_views.py -- \
    --input mesh.glb --output views/ [--views 8] [--size 512]

Renders textured Workbench views (flat studio light, so the baked albedo is what
you see) at even azimuths, 20 degrees above the horizon, plus a top view.
"""
from __future__ import annotations

import argparse
import math
import sys
from pathlib import Path

import bpy
from mathutils import Vector


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--views", type=int, default=8)
    parser.add_argument("--size", type=int, default=512)
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:])
    args.output.mkdir(parents=True, exist_ok=True)

    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.gltf(filepath=str(args.input))
    meshes = [o for o in bpy.context.scene.objects if o.type == "MESH"]
    corners = [o.matrix_world @ Vector(c) for o in meshes for c in o.bound_box]
    low = Vector(tuple(min(c[i] for c in corners) for i in range(3)))
    high = Vector(tuple(max(c[i] for c in corners) for i in range(3)))
    centre = (low + high) / 2
    radius = (high - low).length / 2

    scene = bpy.context.scene
    scene.render.engine = "BLENDER_WORKBENCH"
    scene.display.shading.light = "STUDIO"
    scene.display.shading.color_type = "TEXTURE"
    scene.render.resolution_x = scene.render.resolution_y = args.size
    scene.render.film_transparent = False
    scene.world = bpy.data.worlds.new("World")
    camera_data = bpy.data.cameras.new("Camera")
    camera_data.type = "ORTHO"
    camera_data.ortho_scale = radius * 2.3
    camera = bpy.data.objects.new("Camera", camera_data)
    scene.collection.objects.link(camera)
    scene.camera = camera

    # Blender is Z-up; the glTF importer maps glTF +Y up to Blender +Z and
    # glTF +Z (asset front) to Blender -Y.
    shots = [(f"view_{i:02d}_az{int(360 * i / args.views):03d}", 360 * i / args.views, 20.0)
             for i in range(args.views)] + [("view_top", 0.0, 89.0)]
    for name, azimuth, elevation in shots:
        a, e = math.radians(azimuth), math.radians(elevation)
        direction = Vector((math.sin(a) * math.cos(e), -math.cos(a) * math.cos(e),
                            math.sin(e)))
        camera.location = centre + direction * radius * 4
        camera.rotation_euler = (-direction).to_track_quat("-Z", "Y").to_euler()
        scene.render.filepath = str(args.output / f"{name}.png")
        bpy.ops.render.render(write_still=True)


if __name__ == "__main__":
    main()
