"""Turns an asset into one self-contained .glb (textures embedded) for Groundwork, headless:

    blender -b --factory-startup -P to_glb.py -- job.json

job.json: {"files": [...], "textures": dir or null, "unreal": bool, "out": "<path>.glb", "image_format": AUTO|WEBP|JPEG}, or {"jobs": [job, ...]}: many in
one Blender run (each prints ASSETSHELF_GLB or ASSETSHELF_FAILED with its "out"; one failing does not stop the rest).
Imports like the Blender add-on does (same materials), puts the origin at the base (the bounds' bottom centre, where
the model meets the ground) and writes glTF's metres with Y up. Only meshes and the armatures they hang on go out.
"""
import json
import os
import sys

import bpy
import mathutils

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import asset_shelf_bridge as bridge  # noqa: E402


def main():
    job = json.load(open(sys.argv[sys.argv.index('--') + 1]))
    if 'jobs' not in job:
        return convert(job)
    for one in job['jobs']:
        if os.path.isfile(one['out']):
            continue  # done in an earlier run: a run cut short starts again where it stopped
        try:
            convert(one)
        except (Exception, SystemExit) as e:  # noqa: BLE001 - a broken model must not stop the batch
            print('ASSETSHELF_FAILED', json.dumps({'out': one['out'], 'error': str(e)[:300]}), flush=True)


def convert(job):
    bpy.ops.wm.read_homefile(use_empty=True)
    for img in list(bpy.data.images):  # read_homefile keeps nothing, but images loaded by a failed job can linger
        bpy.data.images.remove(img)
    for f in job['files']:
        bridge.import_file(f)
    sc = bpy.context.scene
    meshes = [o for o in sc.objects if o.type == 'MESH']
    bridge.link_textures(meshes, job.get('textures'), unreal=bool(job.get('unreal')), given=job.get('materials'), files=job['files'])
    bpy.context.view_layer.update()
    meshes = [o for o in meshes if o.visible_get()]
    roots = [bridge.allowed_root(f) for f in job['files']] + [job.get('textures')]  # what the import itself may read
    dropped = bridge.drop_outside_images(roots)
    if dropped:
        print(f'left out {dropped} images outside the asset\'s pack', flush=True)
    if not meshes:
        raise SystemExit('no mesh to send')
    pts = [o.matrix_world @ mathutils.Vector(c) for o in meshes for c in o.bound_box]
    lo = mathutils.Vector((min(p.x for p in pts), min(p.y for p in pts), min(p.z for p in pts)))
    hi = mathutils.Vector((max(p.x for p in pts), max(p.y for p in pts), max(p.z for p in pts)))
    # origin at the base: shift every top-level object so the bounds' bottom centre lands on 0,0,0 (Blender is Z up)
    shift = mathutils.Vector(((lo.x + hi.x) / 2, (lo.y + hi.y) / 2, lo.z))
    for o in sc.objects:
        if o.parent is None:
            o.location -= shift
    keep = set(meshes) | {o.parent for o in meshes if o.parent and o.parent.type == 'ARMATURE'}
    for o in sc.objects:
        o.select_set(o in keep)
    # the FBX importer turns a model's specular into twice the usual strength: everything came out pale and glossy
    for m in bpy.data.materials:
        for n in (m.node_tree.nodes if m.node_tree else []):
            if n.type == 'BSDF_PRINCIPLED' and not n.inputs['Specular IOR Level'].links:
                n.inputs['Specular IOR Level'].default_value = 0.5
                if not n.inputs['Specular Tint'].links:
                    n.inputs['Specular Tint'].default_value = (1, 1, 1, 1)
    # an alpha wired straight from a texture without holes (the FBX importer does that) makes the material "see-through"
    # in glTF, and viewers then draw it with sorting errors: unplug it; real cut-outs (through Round) stay
    for m in bpy.data.materials:
        for n in (m.node_tree.nodes if m.node_tree else []):
            if n.type == 'BSDF_PRINCIPLED' and (ln := n.inputs['Alpha'].links) and ln[0].from_node.type == 'TEX_IMAGE' \
                    and not bridge.has_holes(ln[0].from_node.image):
                m.node_tree.links.remove(ln[0])
    # a texture node whose file was never found would go out as a texture without an image, which viewers fail on:
    # drop it, the material keeps its plain colour
    for m in bpy.data.materials:
        for n in list(m.node_tree.nodes if m.node_tree else []):
            if n.type == 'TEX_IMAGE' and (n.image is None or n.image.size[0] == 0):
                m.node_tree.nodes.remove(n)
    # ponytail: textures capped at 2048 px (a pack's 4K maps made a 1 m prop 41 MB); raise MAX if a map needs more
    MAX = 2048
    for img in bpy.data.images:
        w, h = img.size
        if max(w, h) > MAX:
            img.scale(max(1, w * MAX // max(w, h)), max(1, h * MAX // max(w, h)))
    out = job['out']
    bpy.ops.export_scene.gltf(filepath=out, export_format='GLB', use_selection=True, export_apply=True,
                              export_yup=True, export_animations=False, export_cameras=False, export_lights=False,
                              export_image_format=job.get('image_format', 'AUTO'))  # WEBP: a fifth of the size, for web pages
    if not os.path.isfile(out):
        raise SystemExit('the glTF export wrote nothing')
    size = hi - lo
    print('ASSETSHELF_GLB', json.dumps({'size': [size.x, size.y, size.z], 'out': out}), flush=True)


main()
