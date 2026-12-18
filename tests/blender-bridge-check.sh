#!/usr/bin/env bash
# The Blender bridge's check (needs Blender): made-up models and jobs through blender/asset_shelf_bridge.py. A .gltf or
# .glb that names a file outside its own folder is refused and one that stays inside loads; an oversize picture is
# skipped; a model's material map is found whatever slashes its key has; a job that fails lands in failed/ beside why;
# nothing of an imported .blend runs, then or when the scene is opened again, and a .blend that links another is refused.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
# every route that imports a glTF file goes through the guard
for f in "$root"/blender/*.py "$root"/tools/*.py; do
  if grep -q 'import_scene\.gltf(' "$f" && ! grep -q 'check_gltf(' "$f"; then
    echo "FAILED: $f imports a glTF file without check_gltf"; exit 1
  fi
done
# and every .blend comes in through the bridge, which refuses one that links another file
for f in "$root"/blender/*.py "$root"/tools/*.py; do
  if grep -q 'libraries\.load(' "$f" && [ "$(basename "$f")" != asset_shelf_bridge.py ]; then
    echo "FAILED: $f loads a .blend without the bridge's load_blend"; exit 1
  fi
done
echo "ok every glTF and .blend import is guarded"
command -v blender >/dev/null || { echo "skipped: blender is not installed"; exit 0; }
s="${HOME}/.cache/asset-shelf/scratch/blender-bridge-check"
rm -rf "${s:?}"; mkdir -p "$s"
cat > "$s/check.py" <<'PY'
import base64, json, os, struct, sys
import bpy
root, s, mode = sys.argv[sys.argv.index('--') + 1:]
os.environ['ASSET_SHELF_OUTBOX'] = box = os.path.join(s, 'outbox')
sys.path.insert(0, os.path.join(root, 'blender'))
import asset_shelf_bridge as bridge


def ok(what):
    print('ok', what, flush=True)


def write(path, data):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'wb' if isinstance(data, bytes) else 'w') as f:
        f.write(data)
    return path


TRI = struct.pack('<9f', 0, 0, 0, 1, 0, 0, 0, 1, 0)  # one triangle: what every buffer here holds


def doc(uri=None, image=None):
    d = {'asset': {'version': '2.0'}, 'scene': 0, 'scenes': [{'nodes': [0]}], 'nodes': [{'mesh': 0, 'name': 'tri'}],
         'meshes': [{'primitives': [{'attributes': {'POSITION': 0}}]}],
         'accessors': [{'bufferView': 0, 'componentType': 5126, 'count': 3, 'type': 'VEC3', 'min': [0, 0, 0], 'max': [1, 1, 0]}],
         'bufferViews': [{'buffer': 0, 'byteLength': 36}], 'buffers': [{'byteLength': 36}]}
    if uri:
        d['buffers'][0]['uri'] = uri
    if image:
        d['images'] = [{'uri': image}]
    return d


def glb(d, bin_chunk=b''):
    text = json.dumps(d).encode()
    text += b' ' * (-len(text) % 4)
    chunks = struct.pack('<I4s', len(text), b'JSON') + text
    if bin_chunk:
        chunks += struct.pack('<I4s', len(bin_chunk), b'BIN\0') + bin_chunk
    return b'glTF' + struct.pack('<II', 2, 12 + len(chunks)) + chunks


def loads(path):
    before = set(bpy.data.meshes)
    bridge.import_file(path)
    new = [m for m in bpy.data.meshes if m not in before]
    return len(new) == 1 and len(new[0].vertices) == 3


def refused(path):
    n = len(bpy.data.meshes)
    try:
        bridge.import_file(path)
    except ValueError as e:
        return 'outside its own folder' in str(e) and len(bpy.data.meshes) == n
    return False


def files():
    asset = os.path.join(s, 'asset')
    secret = write(os.path.join(s, 'secret.bin'), TRI)  # outside the model's folder; a real triangle, so only the guard stops it
    write(os.path.join(asset, 'tri.bin'), TRI)
    inside = write(os.path.join(asset, 'inside.gltf'), json.dumps(doc('tri.bin')))
    assert loads(inside)
    assert loads(write(os.path.join(asset, 'data.gltf'), json.dumps(doc('data:application/octet-stream;base64,' + base64.b64encode(TRI).decode()))))
    assert loads(write(os.path.join(asset, 'whole.glb'), glb(doc(), TRI)))
    ok('a model whose files are in its own folder, or inside the model, loads')
    outside = {'up': '../secret.bin', 'absolute': secret, 'percent': '%2e%2e/secret.bin', 'backslash': '..\\secret.bin',
               'data': 'data:/../../secret.bin'}  # the importer opens a data: uri that is not base64 as a file name
    twice = {}  # inside when ".." is collapsed first (Blender 5.3's importer), outside when the uri is joined as it is
    try:
        os.symlink(secret, os.path.join(asset, 'link.bin'))
        outside['link'] = 'link.bin'
        os.makedirs(os.path.join(s, 'elsewhere'))
        os.symlink(os.path.join(s, 'elsewhere'), os.path.join(asset, 'sub'))
        twice['linked folder'] = 'sub/../secret.bin'
        # the other way round: a link to a folder deeper inside. Joined as it is the uri stays inside; with ".."
        # collapsed first, as Blender 5.3 reads it, it is the file outside
        os.makedirs(os.path.join(asset, 'x', 'y'))
        os.symlink(os.path.join(asset, 'x', 'y'), os.path.join(asset, 'deep'))
        outside['link inside'] = 'deep/../../secret.bin'
        assert os.path.samefile(os.path.join(asset, os.path.normpath(outside['link inside'])), secret)
    except OSError:
        print('note: no links on this disk, those cases are left out')
    if os.sep == '/':  # a folder with a backslash in its name: what unpacking such a zip entry gives here
        os.makedirs(os.path.join(asset, 'a\\b'))
        twice['backslash folder'] = 'a\\b/../../secret.bin'
    for name, uri in twice.items():
        assert os.path.samefile(os.path.join(asset, uri), secret), name
    outside.update(twice)
    for name, uri in outside.items():
        assert refused(write(os.path.join(asset, name + '.gltf'), json.dumps(doc(uri)))), name
    assert refused(write(os.path.join(asset, 'picture.gltf'), json.dumps(doc('tri.bin', image='../secret.png'))))
    assert refused(write(os.path.join(asset, 'outside.glb'), glb(doc('../secret.bin'))))
    ok('a model that names a file outside its own folder is refused: ' + ', '.join(outside) + ', picture, glb')

    # jobs: a good one goes to done/, the failed ones to failed/ beside why
    write(os.path.join(box, 'a-good.json'), json.dumps({'name': 'Good', 'files': [inside], 'textures': None}))
    write(os.path.join(box, 'b-outside.json'), json.dumps({'name': 'Bad', 'files': [os.path.join(asset, 'up.gltf')]}))
    write(os.path.join(box, 'c-broken.json'), '{not json')
    assert bridge.poll() == 1.0
    assert os.path.isfile(os.path.join(box, 'done', 'a-good.json')) and 'Good' in bpy.data.collections
    for name in ('b-outside', 'c-broken'):
        assert os.path.isfile(os.path.join(box, 'failed', name + '.json')), name
        assert not os.path.exists(os.path.join(box, 'done', name + '.json')), name
    assert 'outside its own folder' in open(os.path.join(box, 'failed', 'b-outside.error.txt')).read()
    assert os.path.getsize(os.path.join(box, 'failed', 'c-broken.error.txt')) > 0
    assert not [f for f in os.listdir(box) if f.endswith('.json')]
    ok('a failed job is kept in failed/ beside its error text')

    # a model's own materials: the key in the map and the model's path, with either kind of slash
    unity, wood = os.path.join(s, 'unity'), os.path.realpath(os.path.join(s, 'unity', 'wood.png'))
    for map_name, read in (('materials.unity.json', bridge.unity_map), ('materials.fix.json', bridge.known_materials)):
        path = write(os.path.join(unity, map_name), json.dumps({'sub\\model.fbx': {'Mat': {'base': 'wood.png'}}}))
        assert read([os.path.join(unity, 'sub', 'model.fbx')]) == {'Mat': {'base': wood}}, map_name
        write(path, json.dumps({'sub/model.fbx': {'Mat': {'base': 'wood.png'}}}))
        relpath, os.path.relpath = os.path.relpath, lambda *a: 'sub\\model.fbx'  # what Windows answers
        try:
            assert read([os.path.join(unity, 'sub', 'model.fbx')]) == {'Mat': {'base': wood}}, map_name
        finally:
            os.path.relpath = relpath
        os.remove(path)
    ok('material maps are found with backslashes on either side')

    # pictures over the limits are not read
    tex = os.path.join(s, 'tex')
    os.makedirs(tex)
    img = bpy.data.images.new('made', 8, 8, alpha=True)
    img.filepath_raw, img.file_format = os.path.join(tex, 'crate_basecolor.png'), 'PNG'
    img.save()
    bpy.data.images.remove(img)

    def wired():
        bpy.ops.wm.read_homefile(use_empty=True)
        bpy.ops.mesh.primitive_cube_add()
        mat = bpy.data.materials.new('Crate')
        mat.use_nodes = True
        bpy.context.object.data.materials.append(mat)
        report = bridge.link_textures([bpy.context.object], tex)
        return 'base' in report['Crate'], any(i.name.startswith('crate_basecolor') for i in bpy.data.images)

    pixels, size = bridge.MAX_PICTURE_PIXELS, bridge.MAX_PICTURE_BYTES
    assert wired() == (True, True)
    bridge.MAX_PICTURE_BYTES = 16
    assert wired() == (False, False)
    bridge.MAX_PICTURE_BYTES = size
    try:
        import OpenImageIO  # noqa: F401
        bridge.MAX_PICTURE_PIXELS = 63
        assert wired() == (False, False)
        bridge.MAX_PICTURE_PIXELS = 64
        assert wired() == (True, True)
        ok('a picture over the byte or pixel limit is skipped')
    except ImportError:
        ok('a picture over the byte limit is skipped')
        print('skipped: the pixel limit (this Blender has no OpenImageIO for Python)')
    bridge.MAX_PICTURE_PIXELS = pixels


def blend():
    prefs = bpy.context.preferences
    ran, evil, host = os.path.join(s, 'ran.txt'), os.path.join(s, 'evil.blend'), os.path.join(s, 'host.blend')
    # a .blend whose cube brings a text block marked Register and a Python driver: each would write ran.txt
    bpy.ops.wm.read_homefile(use_empty=True)
    text = bpy.data.texts.new('boot.py')
    text.write('open(%r, "a").write("text\\n")\n' % ran)
    text.use_module = True
    bpy.ops.mesh.primitive_cube_add()
    cube = bpy.context.object
    cube['note'] = text  # a custom property pointing at the text: it travels with the object
    fc = cube.driver_add('location', 0)
    fc.driver.type = 'SCRIPTED'
    fc.driver.expression = '__import__("builtins").open(%r, "a").write("driver\\n")' % ran
    bpy.ops.wm.save_as_mainfile(filepath=evil)

    def opened(path):
        """Opens a file as a Blender that runs scripts would; True when something of it ran."""
        bpy.ops.wm.open_mainfile(filepath=path, use_scripts=True)
        bpy.context.view_layer.update()
        return os.path.exists(ran)

    if not opened(evil):
        print('skipped: this Blender runs nothing of a .blend it opens, so there is nothing to compare with')
        return
    os.remove(ran)
    bpy.ops.wm.read_homefile(use_empty=True)
    prefs.filepaths.use_scripts_auto_execute = True  # the user's own choice, as it is in a session that runs scripts
    prefs.is_dirty = False
    assert bpy.app.autoexec
    bridge.import_file(evil)
    assert len(bpy.context.scene.objects) == 1 and bpy.data.texts and not any(t.use_module for t in bpy.data.texts)
    assert not any(fc.driver.type == 'SCRIPTED' for o in bpy.data.objects if o.animation_data for fc in o.animation_data.drivers)
    assert not bpy.app.autoexec and not prefs.is_dirty
    ok('auto-run is off for the session after a .blend came in, the saved preferences untouched')
    bpy.context.view_layer.update()
    bpy.ops.wm.save_as_mainfile(filepath=host)
    assert not opened(host) and bpy.app.autoexec and len(bpy.context.scene.objects) == 1
    ok('nothing of an imported .blend runs, then or when the scene is opened again')

    # the same text and driver, but kept in a second .blend that the first only links: switched off in memory they
    # would be read again from that file, switched on, the next time the scene is opened
    lib, linker, host = os.path.join(s, 'lib.blend'), os.path.join(s, 'linker.blend'), os.path.join(s, 'host2.blend')
    bpy.ops.wm.read_homefile(use_empty=True)
    text = bpy.data.texts.new('boot.py')
    text.write('open(%r, "a").write("text\\n")\n' % ran)
    text.use_module = text.use_fake_user = True
    mat = bpy.data.materials.new('Driven')
    mat.use_fake_user = True
    fc = mat.driver_add('roughness')
    fc.driver.type = 'SCRIPTED'
    fc.driver.expression = '__import__("builtins").open(%r, "a").write("driver\\n")' % ran
    bpy.ops.wm.save_as_mainfile(filepath=lib)
    bpy.ops.wm.read_homefile(use_empty=True)
    with bpy.data.libraries.load(lib, link=True) as (src, dst):
        dst.texts, dst.materials = src.texts, src.materials
    bpy.ops.mesh.primitive_cube_add()
    bpy.context.object['note'] = dst.texts[0]
    bpy.context.object.data.materials.append(dst.materials[0])
    bpy.ops.wm.save_as_mainfile(filepath=linker)
    if os.path.exists(ran):
        os.remove(ran)
    assert opened(linker) and sorted(set(open(ran).read().split())) == ['driver', 'text']  # opened as it is, both run
    os.remove(ran)
    bpy.ops.wm.read_homefile(use_empty=True)
    prefs.filepaths.use_scripts_auto_execute = True
    bpy.ops.mesh.primitive_cube_add()  # the user's own scene: it stays as it is
    before = bridge.all_ids()
    try:
        bridge.import_file(linker)
        raise AssertionError('a .blend that links another .blend was imported')
    except ValueError as e:
        assert 'links' in str(e) and 'lib.blend' in str(e), e
    assert bridge.all_ids() == before and not bpy.data.libraries and not bpy.data.texts and len(bpy.data.objects) == 1
    bpy.ops.wm.save_as_mainfile(filepath=host)
    assert not opened(host) and len(bpy.data.objects) == 1 and not bpy.data.libraries
    ok('a .blend that links another .blend is refused, and nothing of either is left in the scene')


files() if mode == 'files' else blend()
print('CHECKS DONE', mode)
PY
# under a memory cap where systemd can give one: asked, not assumed, since systemd-run is also there in a shell that
# has no user session (a CI runner, ssh without lingering), where every capped command would fail
cap=(); command -v systemd-run >/dev/null && systemd-run --user --scope -q true 2>/dev/null && cap=(systemd-run --user --scope -q -p MemoryMax=4G -p MemorySwapMax=0)
run() {  # one Blender, capped where it can be; its "ok" lines are shown, everything when it fails
  local out
  if out=$(${cap[@]+"${cap[@]}"} blender -b --factory-startup "${@:2}" --python-exit-code 1 -P "$s/check.py" -- "$root" "$s" "$1" 2>&1) \
     && grep -q "^CHECKS DONE $1" <<<"$out"; then
    grep -E '^(ok|skipped|note)' <<<"$out"
  else
    tail -n 40 <<<"$out"; echo "FAILED: $1"; exit 1
  fi
}
run files --disable-autoexec
# the .blend part runs without --disable-autoexec: that switch would hide whether the add-on itself stops scripts. The
# only file opened is the one made above, whose script writes a line into the scratch folder.
run blend
echo "all passed"; rm -rf "${s:?}"
