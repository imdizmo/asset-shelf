#!/usr/bin/env bash
# The Blender bridge's check (needs Blender): made-up models and jobs through blender/asset_shelf_bridge.py. A .gltf or
# .glb that names a file outside its own folder is refused and one that stays inside loads; in a pack (<pack>/raw/...)
# the pictures and buffers may sit in a folder beside the model's, and nothing may leave raw/: not a glTF's files, not
# an OBJ's material file (named in a line of any length, or its own <model>.mtl as a link), not a picture an OBJ's
# material file or an FBX names; a material file that names a picture on another computer, a device or a pipe is
# refused. A picture that is too large, unpacks to too much (pages, channels) or cannot be read is skipped; a model's
# material map is found whatever slashes its key has; a job that fails lands in failed/ beside why; nothing of an
# imported .blend runs, then or when the scene is opened again, and a .blend that links another is refused.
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
# and every FBX and OBJ, whose pictures the bridge keeps inside the pack
for f in "$root"/blender/*.py "$root"/tools/*.py; do
  if grep -qE 'import_scene\.fbx\(|wm\.obj_import\(' "$f" && [ "$(basename "$f")" != asset_shelf_bridge.py ]; then
    echo "FAILED: $f imports an FBX or OBJ file without the bridge's import_file"; exit 1
  fi
done
echo "ok every glTF, FBX, OBJ and .blend import is guarded"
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
    if image:  # on a material, so that the importer opens it
        d['images'], d['textures'] = [{'uri': image}], [{'source': 0}]
        d['materials'] = [{'pbrMetallicRoughness': {'baseColorTexture': {'index': 0}}}]
        d['meshes'][0]['primitives'][0]['material'] = 0
    return d


def png(path, side):
    """A picture file made here; its side tells the pictures apart afterwards."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    img = bpy.data.images.new('made', side, side, alpha=True)
    img.filepath_raw, img.file_format = path, 'PNG'
    img.save()
    bpy.data.images.remove(img)
    return path


def where(img):
    """The file Blender reads for a picture: a backslash is a slash to it."""
    return os.path.realpath(bpy.path.abspath(img.filepath).replace('\\', '/'))


def empty():
    bpy.ops.wm.read_homefile(use_empty=True)
    for img in list(bpy.data.images):
        bpy.data.images.remove(img)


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


def refused(path, why='outside its own folder'):
    n, pictures = len(bpy.data.meshes), len(bpy.data.images)
    try:
        bridge.import_file(path)
    except ValueError as e:
        return why in str(e) and len(bpy.data.meshes) == n and len(bpy.data.images) == pictures
    return False


def pack(secret):
    """A pack as a library keeps it, <pack>/raw/<format>/...: a model may read what is under raw/ and nothing else."""
    raw = os.path.join(s, 'pack', 'raw')
    inside = lambda p: os.path.realpath(p).startswith(os.path.realpath(raw) + os.sep)  # noqa: E731
    elsewhere = png(os.path.join(s, 'elsewhere', 'side.png'), 16)  # outside the pack; the pack's own side.png is 4 wide
    hidden = png(os.path.join(s, 'secret.png'), 16)
    write(os.path.join(s, 'pack', 'outside.bin'), TRI)  # in the pack's folder, but not under raw

    # glTF
    model = os.path.join(raw, 'gltf', 'model')
    side = png(os.path.join(raw, 'gltf', 'textures', 'side.png'), 4)
    buffer = write(os.path.join(raw, 'gltf', 'buffers', 'tri.bin'), TRI)

    def gltf(name, uri, image=None):
        return write(os.path.join(model, name + '.gltf'), json.dumps(doc(uri, image=image)))

    for name, sep in (('beside', '/'), ('backslashes', '\\')):
        empty()
        assert loads(gltf(name, sep.join(('..', 'buffers', 'tri.bin')), sep.join(('..', 'textures', 'side.png')))), name
        assert [tuple(i.size) for i in bpy.data.images] == [(4, 4)], name
    ok('in a pack, buffers and pictures in a folder beside the model\'s load, with either kind of slash')
    empty()
    barred = {  # refused whatever they point at: forms Blender can read another way than they were checked
        'encoded backslash': ('..%5Cbuffers%5Ctri.bin', None, 'encoded backslash'),
        'encoded backslash picture': ('../buffers/tri.bin', '..%5C..%5C..%5C..%5Csecret.png', 'encoded backslash'),
        'absolute': (buffer, None, 'absolute path'), 'absolute picture': ('../buffers/tri.bin', side, 'absolute path'),
        'encoded slash': ('%2F' + buffer.lstrip('/').replace('/', '%2F'), None, 'absolute path'),
        'file address': ('file://' + buffer, None, 'absolute path'), 'drive': ('C:/buffers/tri.bin', None, 'absolute path'),
        'drive with backslashes': ('C:\\buffers\\tri.bin', None, 'absolute path'),
        'share': ('\\\\host\\share\\tri.bin', None, 'absolute path'), 'web': ('https://example.invalid/tri.bin', None, 'absolute path'),
        'tiles': ('../buffers/tri.bin', '../textures/side.<UDIM>.png', 'set of tiles'),
        'leaves raw': ('../../../outside.bin', None, 'outside its own pack'),
        'leaves the pack': ('../../../../secret.bin', None, 'outside its own pack'),
        'picture leaves the pack': ('../buffers/tri.bin', '../../../../secret.png', 'outside its own pack'),
    }
    assert os.path.samefile(os.path.join(model, '../../../../secret.png'), hidden) and os.path.samefile(os.path.join(model, '../../../../secret.bin'), secret)
    for name, (uri, image, why) in barred.items():
        assert refused(gltf(name, uri, image), why), name
    ok('in a pack, a glTF reference is refused when it leaves raw/ or is written as: ' + ', '.join(barred))

    # OBJ: the material file it names, and the pictures that file names
    def obj(name, lib, mtl=None):
        if mtl:
            write(os.path.join(raw, 'obj', name, 'm.mtl'), 'newmtl M\n' + mtl + '\n')
        return write(os.path.join(raw, 'obj', name, 'tri.obj'),
                     lib + '\no tri\nv 0 0 0\nv 1 0 0\nv 0 1 0\nvt 0 0\nvt 1 0\nvt 0 1\nusemtl M\nf 1/1 2/2 3/3\n')

    own = png(os.path.join(raw, 'obj', 'textures', 'side.png'), 4)
    write(os.path.join(raw, 'obj', 'shared', 'm.mtl'), 'newmtl M\nmap_Kd ../textures/side.png\n')
    evil = write(os.path.join(s, 'evil.mtl'), 'newmtl M\nmap_Kd secret.png\n')
    for name, lib, mtl in (('beside', 'mtllib m.mtl', 'map_Kd ../textures/side.png'), ('shared', 'mtllib ../shared/m.mtl', None)):
        empty()
        bridge.import_file(obj(name, lib, mtl))
        assert [where(i) for i in bpy.data.images] == [os.path.realpath(own)], name
    ok('an OBJ\'s material file and pictures in folders beside its own, inside raw/, are used')
    up = '../../../../'
    assert os.path.normpath(os.path.join(raw, 'obj', 'x', up, 'evil.mtl')) == evil
    for name, mtl in (('absolute', 'map_Kd ' + elsewhere), ('up', 'map_Kd ' + up + 'elsewhere/side.png'),
                      ('backslashes', 'map_Kd ' + up.replace('/', '\\') + 'elsewhere\\side.png'),
                      ('options', 'map_Bump -bm 0.5 ' + elsewhere), ('quoted', 'map_Kd "' + elsewhere + '"')):
        empty()
        path = obj('out ' + name, 'mtllib m.mtl', mtl)
        bridge.import_file(path)
        assert len(bpy.data.images) == 1 and all(inside(where(i)) and not i.has_data for i in bpy.data.images), name
        # as on a computer without the author's folders: missing, and found by its name among the pack's pictures
        meshes = [o for o in bpy.context.scene.objects if o.type == 'MESH']
        bridge.link_textures(meshes, os.path.join(raw, 'obj'), files=[path])
        assert [where(i) for i in bpy.data.images] == [os.path.realpath(own)], name
        assert tuple(bpy.data.images[0].size) == (4, 4), name
    ok('a picture an OBJ\'s material file names outside the pack is not read: the pack\'s own picture of that name is')
    for name, lib in (('up', 'mtllib ' + up + 'evil.mtl'), ('quoted', 'mtllib "' + up + 'evil.mtl"'), ('indented', ' \tmtllib\t' + up + 'evil.mtl  '),
                      ('joined lines', 'mtllib \\\n' + up + 'evil.mtl'),
                      # a large model is looked through 4 MB at a time: the word lies across the first two blocks
                      ('across blocks', '#' * ((4 << 20) - 4) + '\nmtllib ' + up + 'evil.mtl')):
        empty()
        assert refused(obj('lib ' + name, lib), 'material file outside its own pack'), name
    ok('an OBJ that names a material file outside raw/ is refused')
    # Blender takes a line of any length. Read 64 KB at a time, the word can lie across two pieces, and the name can
    # come a piece after the word or be cut off in the middle: a line that long with the word in it is refused whole
    far = ' ' * 65533
    for name, lib in (('indent', far + 'mtllib ' + up + 'evil.mtl'), ('indent behind comments', '# c\n' * 3000 + far + 'mtllib ' + up + 'evil.mtl'),
                      ('name a piece later', 'mtllib' + ' ' * 65530 + up + 'evil.mtl'),
                      ('name cut', 'mtllib' + ' ' * (65536 - 8) + 'a/' + up + '../evil.mtl'),
                      ('longer indent', ' ' * 200000 + 'mtllib ' + up + 'evil.mtl'),
                      ('longer indent later', 'v 0 0 0\n' * 9000 + ' ' * 200000 + 'mtllib ' + up + 'evil.mtl'),
                      ('joined without end', 'mtllib \\\n' + '\\\n' * 100 + up + 'evil.mtl')):
        empty()
        assert refused(obj('long ' + name, lib), 'line too long to check'), name
    empty()  # and a long line without the word is no reason: the ordinary line after it is read as ever
    bridge.import_file(obj('long comment', '#' + ' ' * 70000 + '\nmtllib \\\n \\\nm.mtl', 'map_Kd ../textures/side.png'))
    assert [where(i) for i in bpy.data.images] == [os.path.realpath(own)]
    ok('an OBJ with the word mtllib in a line too long to check is refused, wherever in the line the word and the name are')
    try:
        # <model>.mtl is read without being named; and Blender keeps a byte such as 0x01 in a name, where x.mtl is
        # another file
        for name, lib, link in (('own name', '# no material file named', 'tri.mtl'), ('odd byte', 'mtllib \x01x.mtl', '\x01x.mtl')):
            empty()
            path = obj('link ' + name, lib)
            write(os.path.join(os.path.dirname(path), 'x.mtl'), 'newmtl M\n')
            os.symlink(evil, os.path.join(os.path.dirname(path), link))
            assert refused(path, 'material file outside its own pack'), name
        ok('an OBJ is refused when its own <model>.mtl, or a material file named with a byte Blender keeps, is a link that leads outside')
    except OSError:
        print('note: no links on this disk, the linked material files are left out')
    # what a material file may not even name: Blender tries a picture's name as it is written before it is repointed
    barred = {'share': ('map_Kd \\\\host\\share\\side.png', 'another computer'), 'share with slashes': ('map_Kd //host/share/side.png', 'another computer'),
              'share behind options': ('map_Bump -bm 0.5 -clamp on \\\\host\\share\\side.png', 'another computer'),
              'share behind a plus': ('map_Kd -o 1 2 +//host/share/side.png', 'another computer'),
              'share in quotes': ('map_Kd "/"/host/share/side.png', 'another computer'), 'share after a tab': (' \tbump\t\\\\host\\share\\side.png', 'another computer'),
              'device namespace': ('norm \\\\.\\pipe\\side', 'another computer'), 'too many words': ('map_Kd ' + 'a ' * 70 + 'side.png', 'too many words')}
    held = None
    if os.name == 'posix':
        pipe = os.path.join(s, 'pipe.png')
        os.mkfifo(pipe)
        # held open here, so that a Blender that does open it comes back and this check fails instead of waiting for ever
        held = os.open(pipe, os.O_RDWR | os.O_NONBLOCK)
        barred.update({'pipe': ('map_Kd ' + pipe, 'not a file'), 'pipe by ..': ('map_Kd ' + up + 'pipe.png', 'not a file'),
                       'pipe behind a plus': ('map_Kd -bm +' + pipe, 'not a file'), 'device': ('refl /dev/null', 'not a file')})
    for name, (mtl, why) in barred.items():
        empty()
        assert refused(obj('map ' + name, 'mtllib m.mtl', mtl), why), name
    empty()  # the same in the material file that is read without being named
    path = obj('map own name', '# no material file named')
    write(os.path.join(os.path.dirname(path), 'tri.mtl'), 'newmtl M\nmap_Kd //host/share/side.png\n')
    assert refused(path, 'another computer')
    empty()  # one material file named over and over is one; a model that names more than are checked is refused
    assert loads(obj('map often', 'mtllib m.mtl\n' * 200, 'Kd 1 0 0'))
    assert refused(obj('map many', ''.join('mtllib m%d.mtl\n' % i for i in range(bridge.MAX_MTL_FILES + 1))), 'more material files')
    limit, bridge.MAX_MTL_BYTES = bridge.MAX_MTL_BYTES, 8
    assert refused(obj('map large', 'mtllib m.mtl', 'map_Kd ../textures/side.png'), 'too large to check')
    bridge.MAX_MTL_BYTES = limit
    if held is not None:
        os.close(held)
        os.remove(pipe)
    ok('an OBJ is refused when it names too many material files, one is too large to check, or one names a picture as: ' + ', '.join(barred))

    # FBX, written by Blender itself with the texture path it is given; what its importer is handed and where it
    # searches is written down (it opens a picture at once, and walks folders for one it does not find)
    def fbx(name, picture):
        empty()
        bpy.ops.mesh.primitive_cube_add()
        mat = bpy.data.materials.new('Crate')
        mat.use_nodes = True
        tex = mat.node_tree.nodes.new('ShaderNodeTexImage')
        tex.image = bpy.data.images.load(picture)
        mat.node_tree.links.new(tex.outputs['Color'], next(n for n in mat.node_tree.nodes if n.type == 'BSDF_PRINCIPLED').inputs['Base Color'])
        bpy.context.object.data.materials.append(mat)
        path = os.path.join(raw, 'fbx', 'model', name + '.fbx')
        os.makedirs(os.path.dirname(path), exist_ok=True)
        bpy.ops.export_scene.fbx(filepath=path, path_mode='RELATIVE')
        return path

    from bpy_extras import image_utils
    near, far = fbx('near', png(os.path.join(raw, 'fbx', 'textures', 'side.png'), 4)), fbx('far', elsewhere)
    handed, walked, load_image, walk = [], [], image_utils.load_image, os.walk

    def brought(path):
        empty()
        del handed[:], walked[:]
        image_utils.load_image = lambda p, *a, **k: (handed.append(p), load_image(p, *a, **k))[1]
        os.walk = lambda top, *a, **k: (walked.append(top), walk(top, *a, **k))[1]
        try:
            bridge.import_file(path)
        finally:
            image_utils.load_image, os.walk = load_image, walk
        return handed and all(inside(p) for p in handed + walked) and all(inside(where(i)) for i in bpy.data.images)

    assert brought(near) and {where(i) for i in bpy.data.images} == {os.path.realpath(os.path.join(raw, 'fbx', 'textures', 'side.png'))}
    assert brought(far), (handed, walked)
    bridge.link_textures([o for o in bpy.context.scene.objects if o.type == 'MESH'], os.path.join(raw, 'fbx'), files=[far])
    base = next(n for n in bpy.data.materials['Crate'].node_tree.nodes if n.type == 'BSDF_PRINCIPLED').inputs['Base Color'].links[0].from_node.image
    assert where(base) == os.path.realpath(os.path.join(raw, 'fbx', 'textures', 'side.png')) and tuple(base.size) == (4, 4)
    os.remove(elsewhere)  # not there: Blender's importer would now search the folder the FBX names for it
    assert brought(far) and walked, (handed, walked)
    ok('an FBX\'s picture beside its folder is used; one outside the pack is neither opened nor searched for there')
    png(elsewhere, 16)
    # for the .glb step below: a model whose picture is in the folder beside its own
    write(os.path.join(s, 'glb.json'), json.dumps({'files': [os.path.join(raw, 'obj', 'beside', 'tri.obj')], 'textures': None,
                                                   'out': os.path.join(s, 'beside.glb')}))
    # and for the index previews: two models that leave the pack, one that stays inside
    models = (os.path.join(model, 'leaves the pack.gltf'), os.path.join(raw, 'obj', 'lib up', 'tri.obj'), os.path.join(model, 'beside.gltf'))
    write(os.path.join(s, 'raw.json'), json.dumps({'size': 32, 'out': os.path.join(s, 'raw-out.json'), 'images': [own], 'files': [
        {'file': os.path.basename(p), 'abs': p, 'thumb': os.path.join(s, f'thumb{i}.png')} for i, p in enumerate(models)]}))


def files():
    asset = os.path.join(s, 'asset')
    secret = write(os.path.join(s, 'secret.bin'), TRI)  # outside the model's folder; a real triangle, so only the guard stops it
    write(os.path.join(asset, 'tri.bin'), TRI)
    inside = write(os.path.join(asset, 'inside.gltf'), json.dumps(doc('tri.bin')))
    assert loads(inside)
    assert loads(write(os.path.join(asset, 'data.gltf'), json.dumps(doc('data:application/octet-stream;base64,' + base64.b64encode(TRI).decode()))))
    assert loads(write(os.path.join(asset, 'whole.glb'), glb(doc(), TRI)))
    ok('a model whose files are in its own folder, or inside the model, loads')
    outside = {'up': '../secret.bin', 'percent': '%2e%2e/secret.bin', 'backslash': '..\\secret.bin', 'zero byte': 'tri%00.bin',
               'too long for Blender': 'a/' * 600 + 'tri.bin',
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
    pack(secret)

    empty()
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
    png(os.path.join(tex, 'crate_basecolor.png'), 8)

    def wired(tex=tex):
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
        # a small first picture says little: four pages of 8 x 8 with four 8-bit channels unpack to 4 x 256 bytes, and
        # forty 16-bit channels are kept as forty 32-bit numbers a pixel
        import numpy
        memory = bridge.MAX_PICTURE_MEMORY
        for kind, name, parts, channels, form, unpacked in (('pages', 'crate_basecolor.tif', 4, 4, 'uint8', 4 * 8 * 8 * 4),
                                                            ('channels', 'crate_basecolor.exr', 1, 40, 'half', 8 * 8 * 40 * 4)):
            path = os.path.join(s, 'tex ' + kind, name)
            os.makedirs(os.path.dirname(path))
            out, spec = OpenImageIO.ImageOutput.create(path), OpenImageIO.ImageSpec(8, 8, channels, form)
            assert out.open(path, [spec] * parts), OpenImageIO.geterror()
            for part in range(parts):
                assert (part == 0 or out.open(path, spec, 'AppendSubimage')) and out.write_image(numpy.zeros((8, 8, channels), dtype='float32'))
            out.close()
            bridge.MAX_PICTURE_MEMORY = 8 * 8 * 4  # what width times height of the first picture alone comes to
            assert wired(os.path.dirname(path)) == (False, False), kind
            bridge.MAX_PICTURE_MEMORY = unpacked - 1
            assert wired(os.path.dirname(path)) == (False, False), kind
            bridge.MAX_PICTURE_MEMORY = unpacked
            assert wired(os.path.dirname(path)) == (True, True), kind
            bridge.MAX_PICTURE_MEMORY = memory
        ok('a picture whose pages or channels unpack to more than the memory limit is skipped')
        write(os.path.join(s, 'tex broken', 'crate_basecolor.png'), b'\x89PNG\r\n\x1a\n and nothing a reader can use')
        assert wired(os.path.join(s, 'tex broken')) == (False, False)
        ok('a picture whose header cannot be read is skipped')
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
# the index previews (tools/blender_raw.py) bring models in through the same guards
if out=$(${cap[@]+"${cap[@]}"} blender -b --factory-startup --disable-autoexec --python-exit-code 1 -P "$root/tools/blender_raw.py" -- "$s/raw.json" 2>&1) \
   && grep -q '^SHELF RAW DONE 3' <<<"$out" && [ "$(grep -c '"error": "ValueError: .* names a ' "$s/raw-out.json")" = 2 ] \
   && grep -q 'leaves the pack.gltf names a file outside its own pack' "$s/raw-out.json" \
   && grep -q 'tri.obj names a material file outside its own pack' "$s/raw-out.json" && grep -q '"triangles": 1' "$s/raw-out.json"; then
  echo "ok an index preview is refused for a model that leaves its pack, and made for one that stays inside"
else
  tail -n 40 <<<"$out"; cat "$s/raw-out.json" 2>/dev/null; echo "FAILED: the index previews"; exit 1
fi
# the .glb for Groundwork and Godot keeps what the import was allowed to read: the picture beside the model's folder
if out=$(${cap[@]+"${cap[@]}"} blender -b --factory-startup --disable-autoexec --python-exit-code 1 -P "$root/blender/to_glb.py" -- "$s/glb.json" 2>&1) \
   && grep -q '^ASSETSHELF_GLB' <<<"$out" && ! grep -q 'left out' <<<"$out" && grep -a -q '"images"' "$s/beside.glb"; then
  echo "ok a .glb made from a model in a pack holds its picture from the folder beside"
else
  tail -n 40 <<<"$out"; echo "FAILED: the .glb of a model with its picture in the folder beside"; exit 1
fi
# the .blend part runs without --disable-autoexec: that switch would hide whether the add-on itself stops scripts. The
# only file opened is the one made above, whose script writes a line into the scratch folder.
run blend
echo "all passed"; rm -rf "${s:?}"
