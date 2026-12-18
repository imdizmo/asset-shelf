"""Asset Shelf bridge: imports what the Asset Shelf app sends to Blender.

The app writes a job (a small JSON file: the model files and a folder of textures) into the outbox folder
(ASSET_SHELF_OUTBOX, or ~/.cache/asset-shelf/outbox). This add-on looks there every second, imports each job's
files into the open scene in a collection named after the asset, links loose textures it can match, and moves the
job to outbox/done/. A job that fails goes to outbox/failed/ with <job>.error.txt beside it (why it failed): moving the
.json back into the outbox tries it again.
"""
import json
import os
import difflib
import re
import stat
import struct
import traceback
from urllib.parse import unquote

import bpy

bl_info = {
    "name": "Asset Shelf Bridge",
    "author": "Asset Shelf contributors",
    "version": (0, 1, 0),
    "blender": (4, 2, 0),
    "location": "Runs in the background",
    "description": "Imports assets sent from the Asset Shelf app",
    "category": "Import-Export",
}

IMAGES = ('.png', '.jpg', '.jpeg', '.tga', '.tif', '.tiff', '.exr', '.webp')
# texture roles by file name (Unreal's T_X_D/_N/_R/_M/_ORM habits and the usual long names)
ROLES = [
    ('orm', re.compile(r'(_orm|_arm|occlusion_?roughness_?metal)', re.I)),
    ('mra', re.compile(r'(_mra|metal_?rough_?(ao|occlusion))', re.I)),
    ('rma', re.compile(r'(_rma\b|rough_?metal_?(ao|occlusion))', re.I)),
    ('base', re.compile(r'(base_?colou?r|albedo|diffu|_d\b|_b\b|_a\b|_bc\b|_col\b|_colou?r\b|_basecolor|_tx\b)', re.I)),
    ('normal', re.compile(r'(normal|_n\b|_nrm\b|_nor\b|_nm\b)', re.I)),
    ('rough', re.compile(r'(rough|_r\b)', re.I)),
    ('metal', re.compile(r'(metal|_m\b)', re.I)),
    ('emit', re.compile(r'(emissi|emission|_e\b)', re.I)),
    ('opacity', re.compile(r'(opacity|_alpha\b|_o\b)', re.I)),
]
# which channel of a packed map holds what
PACKED = {'orm': {'G': 'Roughness', 'B': 'Metallic'}, 'mra': {'R': 'Metallic', 'G': 'Roughness'},
          'rma': {'R': 'Roughness', 'G': 'Metallic'},
          # one channel of a packed map, as the exporter reads it from the material
          **{f'rough_{c.lower()}': {c: 'Roughness'} for c in 'RGB'}, **{f'metal_{c.lower()}': {c: 'Metallic'} for c in 'RGB'}}
WORD = re.compile(r'[a-z]{3,}')
NOISE = {'mat', 'material', 'inst', 'instance', 'tex', 'texture', 'master'}
# a matched picture is read whole into memory: one over any limit is skipped. The pixel limit is an 8K square (a
# small file can unpack to gigabytes); the byte limit is what an 8K picture takes on disk at its largest
MAX_PICTURE_BYTES = 512 << 20
MAX_PICTURE_PIXELS = 8192 * 8192
# what a picture may take in memory once unpacked, with everything in the file counted: every page or layer, every
# depth slice, every channel. The budget is the largest plain picture the pixel limit lets through (an 8K square,
# four channels, 32-bit numbers): 1 GB
MAX_PICTURE_MEMORY = MAX_PICTURE_PIXELS * 4 * 4
MAX_PICTURE_PARTS = 256  # pages or layers looked at in one file; a file with more is skipped unread
# Blender keeps a file path in 1024 bytes and cuts a longer one off: what it would open is then not what was checked
BLENDER_PATH_BYTES = 1024
SCHEME = re.compile(r'[A-Za-z][A-Za-z0-9+.-]*:')  # "C:", "file:", "https:" at the start of a reference
SPACE = bytes(range(33))  # what Blender's OBJ reader takes for white space: every byte up to the space
# a material file is looked through before Blender reads it. It is small text and a model has one or a few: a larger
# file is refused, a model that names more of them is, and so is a picture line with more words than this (the
# picture's name can begin at any of them)
MAX_MTL_BYTES = 4 << 20
MAX_MTL_FILES = 64
MAX_MAP_WORDS = 64
MAP_LINE = re.compile(rb'(?i)map_|bump|refl|norm|disp|decal')  # the lines of a material file that name a picture


def outbox():
    return os.environ.get('ASSET_SHELF_OUTBOX') or os.path.expanduser('~/.cache/asset-shelf/outbox')


def allowed_root(path):
    """The folder a model may read files from, links followed: its pack's raw folder when the model sits under one (a
    library keeps a pack's loose files in <pack>/raw/<format>/..., and many models there keep their pictures in a folder
    beside their own), otherwise the model's own folder. The nearest folder named raw counts, so a library that itself
    sits under a folder of that name does not open one pack to another."""
    folder = os.path.dirname(os.path.abspath(path))
    parts = folder.split(os.sep)
    for i in range(len(parts) - 1, 0, -1):
        if os.path.normcase(parts[i]) == 'raw':
            folder = os.sep.join(parts[:i + 1])
            break
    return os.path.realpath(folder)


def _inside(root, path):
    """True when the file at path is inside the folder root (from allowed_root). The path is read both as it is written
    and with its ".." collapsed first: Blender does one or the other depending on what opens the file, and the two part
    ways behind a folder that is a link. Each reading is followed through ".." and links to the real place."""
    prefix = os.path.normcase(root).rstrip(os.sep) + os.sep
    try:
        return all(len(os.fsencode(p)) < BLENDER_PATH_BYTES and os.path.normcase(os.path.realpath(p)).startswith(prefix)
                   for p in {path, os.path.normpath(path)})
    except (OSError, ValueError):  # a name no file can have (a zero byte in it): nothing that resolves
        return False


def _outside(path, root):
    """How the refusal names what a reference left: the pack for a model in a pack's raw folder, else its folder."""
    return 'outside its own ' + ('folder' if root == os.path.realpath(os.path.dirname(os.path.abspath(path))) else 'pack')


def check_gltf(path):
    """Raises ValueError when a glTF file (.gltf, or a .glb's JSON part) names a file outside allowed_root. Blender's
    importer joins every buffer and image "uri" to the model's folder and reads whatever is there, so a model from a
    stranger could pull any file of this computer in as geometry or as a picture, and out again in what is exported.
    The decision is made on the reference as the importer ends up opening it (io_scene_gltf2's uri_to_path: backslashes
    swapped for slashes, then percent-decoded, then ".." collapsed); a reference that Blender's own code could still
    read another way than Python does is refused outright."""
    with open(path, 'rb') as f:
        data = f.read(20)
        if data[:4] == b'glTF':  # binary: a 12-byte header, then the JSON chunk (length, type, text)
            length, kind = struct.unpack('<I4s', data[12:20]) if len(data) == 20 else (0, b'')
            if kind != b'JSON':
                raise ValueError(f'{os.path.basename(path)} is not a glTF file')
            data = f.read(length)
        else:
            data += f.read()
    doc = json.loads(str(data, encoding='utf-8'))
    folder = os.path.dirname(os.path.abspath(path))
    root = allowed_root(path)
    todo = [doc]
    while todo:  # every "uri" of the file, wherever it is (buffers, images, extensions)
        node = todo.pop()
        if isinstance(node, list):
            todo.extend(node)
        elif isinstance(node, dict):
            todo.extend(node.values())
            uri = node.get('uri')
            # the importer reads a data: uri from memory only when it is base64; any other is opened as a file name
            if not isinstance(uri, str) or (uri.startswith('data:') and ';base64,' in uri):
                continue
            name = unquote(uri.replace('\\', '/'))
            if '\\' in name:
                # written as %5C it is still there after decoding: part of a file name to Python, which reads the
                # buffers, and a slash to Blender, which reads the pictures
                why = 'whose name has an encoded backslash (%5C)'
            elif name.startswith('/') or (SCHEME.match(name) and not name.startswith('data:')):
                why = 'by an absolute path or an address'
            elif '<UDIM>' in name or '<UVTILE>' in name:
                # for the mark Blender opens the numbered files it finds, and none of those was looked at here
                why = 'that is a set of tiles'
            elif all(_inside(root, os.path.join(folder, n)) for n in {name, unquote(uri)}):
                # (as the importer reads it, and joined as it is written: with a folder that has a backslash in its
                # name those are two files, and an importer that does not swap them would open the other)
                continue
            else:
                why = _outside(path, root)
            raise ValueError(f'{os.path.basename(path)} names a file {why} ({uri[:200]}): not imported')


def check_obj(path):
    """Raises ValueError when an .obj would bring in a material file from outside allowed_root: Blender reads the
    file an mtllib line names as the model's materials wherever it is, and <model>.mtl beside the model without being
    told. The lines are read the way Blender's OBJ reader reads them: white space before the word, quotes around the
    name, a backslash at a line's end joining the next line on. Blender takes a line of any length; here a line is
    read whole only when it ends within a piece, and one that is longer is refused when the word is anywhere in it.
    The material files that pass are looked through as well (check_mtl); the pictures they name are dealt with after
    the import (own_picture)."""
    base, folder, root = os.path.basename(path), os.path.dirname(os.path.abspath(path)), allowed_root(path)
    # a block at a time, so a model of any size costs a few MB here; no file name is as long as a piece
    block, piece = 4 << 20, 1 << 16
    joined = re.compile(rb'\\[\x00-\x09\x0b-\x20]*\n\Z')
    long = f'{base} has the word mtllib in a line too long to check: not imported'
    libs = {os.path.splitext(os.path.abspath(path))[0] + '.mtl'}  # the one Blender reads without being told
    with open(path, 'rb') as f:

        def whole():  # the next line, never a cut piece of one
            line = f.readline(piece)
            if len(line) == piece and not line.endswith(b'\n'):
                raise ValueError(long)
            return line

        start, seam, done = 0, b'', 0  # done: where the last line that was taken apart ends, so where a line begins
        while True:
            f.seek(start)
            text = f.read(block)
            if not text:
                break
            first, text = start - len(seam), seam + text  # with the end of the block before: the word can lie across two
            found = text.find(b'mtllib')
            while found >= 0:  # nearly all of a large model has none: no line of it is taken apart
                at = first + found
                if at >= done:
                    # the line the word is in begins after the last line break before the word, looked for one piece
                    # back and no further: a word that far into its line is in a line too long to check
                    back = max(done, at - piece)
                    f.seek(back)
                    cut = f.read(at - back).rfind(b'\n')
                    if cut < 0 and back > done:
                        raise ValueError(long)
                    f.seek(back + cut + 1)
                    parts = [whole()]
                    while joined.search(parts[-1]):
                        parts[-1:] = joined.sub(b'  ', parts[-1]), whole()
                        if len(parts) > 64:  # so that what is joined stays a few MB at most
                            raise ValueError(long)
                    done = f.tell()
                    line = b''.join(parts).lstrip(SPACE)
                    # (otherwise the word is inside a line, or the start of a longer one)
                    if line.startswith(b'mtllib') and not line[6:7].strip(SPACE):
                        # Blender takes tabs, spaces and line ends off the name; any other byte up to the space is
                        # part of it, and is read here both ways
                        for name in {line[7:].strip(b'\t\r\n '), line[7:].strip(SPACE)}:
                            if len(name) > 2 and name.startswith(b'"') and name.endswith(b'"'):
                                name = name[1:-1]
                            name = os.fsdecode(name)
                            # Blender joins the name to the model's folder even when it starts with a slash. A
                            # backslash is part of a file name here and a slash on Windows: both have to stay inside
                            for n in {name, name.replace('\\', '/')} if name else ():
                                lib = folder + os.sep + n.lstrip('/')
                                if lib in libs:
                                    continue  # the same line again
                                if not _inside(root, lib):
                                    raise ValueError(f'{base} names a material file {_outside(path, root)} ({name[:200]}): not imported')
                                libs.add(lib)
                                if len(libs) > MAX_MTL_FILES:
                                    raise ValueError(f'{base} names more material files than are checked ({MAX_MTL_FILES}): not imported')
                found = text.find(b'mtllib', max(found + 6, done - first))
            start, seam = first + len(text), text[-5:]
    # each material file once, however often and by whatever road it is named
    for lib in sorted({os.path.join(os.path.realpath(os.path.dirname(lib)), os.path.basename(lib)) for lib in libs}):
        if not os.path.exists(lib) or os.path.isdir(lib):
            continue  # nothing Blender can read materials from
        if not _inside(root, lib):  # <model>.mtl as a link that leads out
            raise ValueError(f'{base} names a material file {_outside(path, root)} ({os.path.basename(lib)}): not imported')
        check_mtl(lib, base)


def check_mtl(path, model):
    """Raises ValueError when a material file names a picture that Blender must not even try to open. Blender's OBJ
    reader tries each picture name several ways before own_picture can point it back into the pack: joined to the
    material file's folder, as it is written, with spaces for its underscores, and by its file name alone. An author's
    own paths (absolute, with "..") are left to that: Blender looks whether such a file is there and reads nothing of
    it. Refused are a name that starts with two slashes, which on Windows is another computer (asked with the user's
    sign-in) or a device, and a name that leads to something that is not a file: opening a pipe never comes back.
    model is the model's name, for the refusal."""
    base = os.path.basename(path)
    if not os.path.isfile(path):
        raise ValueError(f'{model}: its material file {base} is not a file: not imported')
    if os.path.getsize(path) > MAX_MTL_BYTES:
        raise ValueError(f'{model}: its material file {base} is too large to check (over {MAX_MTL_BYTES >> 20} MB): not imported')
    folder, more = os.path.dirname(path), False
    with open(path, 'rb') as f:
        for line in f:
            text = line.lstrip(SPACE)
            if not (more or MAP_LINE.match(text)):
                continue
            more = bool(re.search(rb'\\[\x00-\x20]*\Z', line))  # a reader that joins lines takes the next one as this one's end
            # as Blender reads the name: every quote dropped, a backslash a slash
            text = text.replace(b'"', b'').replace(b'\\', b'/')
            # the name is what is left after the line's options, so it can begin at any word; and behind any plus
            # sign a word begins with, which Blender takes off where an option's number would stand
            starts = [0]
            for m in re.finditer(rb'[\x00-\x20]+(\+*)', text):
                starts.extend(range(m.start(1), min(m.end(1), m.start(1) + MAX_MAP_WORDS) + 1))
                if len(starts) > MAX_MAP_WORDS:
                    break
            if len(starts) > MAX_MAP_WORDS:
                raise ValueError(f'{model}: its material file {base} has a picture line with too many words to check: not imported')
            for start in starts:
                name = os.fsdecode(text[start:].strip(b'\t\r\n '))
                if name.startswith('//'):
                    raise ValueError(f'{model}: its material file {base} names a picture on another computer or a device ({name[:200]}): not imported')
                for way in {folder + os.sep + name, name, name.replace('_', ' '), os.path.join(folder, os.path.basename(name))} if name else ():
                    try:
                        kind = os.stat(way).st_mode
                    except (OSError, ValueError):
                        continue  # not there, or a name no file can have
                    if not (stat.S_ISREG(kind) or stat.S_ISDIR(kind)):
                        raise ValueError(f'{model}: its material file {base} names something that is not a file ({name[:200]}): not imported')


def own_picture(img, folder, root):
    """Keeps a picture that came in with a model inside the model's allowed_root. An FBX or a material file carries its
    texture paths as the author wrote them, absolute or with "..", and Blender opens whatever is there. A picture
    whose file is outside is pointed at the same file name beside the model instead: found there or missing, as on a
    computer that does not have the author's folders, and link_textures then looks for it by name. Returns True when
    the path was changed."""
    if img.packed_file or img.source in {'GENERATED', 'VIEWER'} or not img.filepath:
        return False
    # as Blender reads the path: a backslash is a slash to it on every system
    where = bpy.path.abspath(img.filepath, library=img.library).replace('\\', '/')
    if os.path.isabs(where) and _inside(root, where):
        return False
    beside = _beside(folder, where)
    img.filepath = beside if _inside(root, beside) else ''
    img.reload()  # what was read of the file outside, if anything, is let go
    return True


def _beside(folder, where):
    name = os.path.basename(where.replace('\\', '/'))
    return os.path.join(folder, 'picture' if name in ('', '.', '..') else name)


def import_fbx(path):
    """Imports an FBX with its pictures looked for inside allowed_root only. Blender's importer takes a texture's path
    from the file (relative, with any number of "..", or absolute), opens the picture at once to see whether it has an
    alpha channel, and when it is not there walks the folder the path names and everything under it for the file name.
    For this one import its picture loader is handed, in place of a path outside, the same file name beside the model."""
    from bpy_extras import image_utils
    folder, root = os.path.dirname(os.path.abspath(path)), allowed_root(path)
    real = image_utils.load_image

    def load_image(imagepath, *args, **kwargs):
        if isinstance(imagepath, str) and not _inside(root, os.path.join(os.getcwd(), imagepath)):
            imagepath = _beside(folder, imagepath)
        img = real(imagepath, *args, **kwargs)
        if img is not None:
            own_picture(img, folder, root)  # found through a link, or by a search that started elsewhere
        return img

    image_utils.load_image = load_image
    try:
        bpy.ops.import_scene.fbx(filepath=path)
    finally:
        image_utils.load_image = real


def no_auto_run():
    """Switches Blender's Auto Run Python Scripts off for the rest of this session, when it is on. It is not put back:
    put back, a driver or script that came in with a pack's .blend and was missed would run at once. The saved
    preferences are left as they were (the switch alone must not make Blender write them)."""
    if not bpy.app.autoexec:
        return
    prefs = bpy.context.preferences
    dirty = prefs.is_dirty
    prefs.filepaths.use_scripts_auto_execute = False
    prefs.is_dirty = dirty
    if bpy.app.autoexec:  # started with --enable-autoexec, which wins over the preference
        print('Asset Shelf: this Blender was started with --enable-autoexec, so Auto Run Python Scripts stays on')
    else:
        print('Asset Shelf: Auto Run Python Scripts is off for the rest of this Blender session, because a .blend from '
              'the library came in (Preferences > Save & Load turns it back on)')


def import_file(path):
    ext = os.path.splitext(path)[1].lower()
    before = set(bpy.data.images)
    if ext == '.fbx':
        import_fbx(path)
    elif ext in ('.glb', '.gltf'):
        check_gltf(path)
        bpy.ops.import_scene.gltf(filepath=path)
    elif ext == '.obj':
        check_obj(path)
        bpy.ops.wm.obj_import(filepath=path)
    elif ext == '.blend':
        # a pack's .blend may carry drivers or scripts: nothing of it may run, now or when the scene is opened again
        no_auto_run()
        for o in load_blend(path):
            bpy.context.scene.collection.objects.link(o)
            o.select_set(True)
    else:
        raise ValueError(f'cannot import {ext}')
    if ext != '.blend':
        # before anything draws, renders or exports them: the pictures the model brought in stay inside its pack
        folder, root = os.path.dirname(os.path.abspath(path)), allowed_root(path)
        moved = sum(own_picture(i, folder, root) for i in list(bpy.data.images) if i not in before)
        if moved:
            print(f'asset shelf: {moved} pictures that {os.path.basename(path)} names {_outside(path, root)} '
                  'are looked for inside it instead')


def load_blend(path):
    """Brings the objects of a .blend into the open file and returns them, with nothing left that could run. Raises
    ValueError, and leaves nothing behind, when the .blend links data from another .blend."""
    before = all_ids()
    with bpy.data.libraries.load(path, link=False) as (src, dst):
        dst.objects = src.objects
    new = all_ids() - before
    # linked data stays in the file it is linked from, which can be any .blend of this computer: its text blocks and
    # drivers can only be switched off in memory, and are read again as they were the next time the scene is opened
    linked = sorted({os.path.basename(i.library.filepath) for i in new
                     if i.library is not None and not isinstance(i, bpy.types.Library)})
    if linked:
        bpy.data.batch_remove(new)
        raise ValueError(f'{os.path.basename(path)} links data from another .blend ({", ".join(linked[:3])}): not imported')
    for idb in new:
        # a text block marked Register runs when the file it sits in is opened: one can come in with an object (a
        # custom property pointing at it is enough) and would run the next time the user opens their own scene
        if isinstance(idb, bpy.types.Text):
            idb.use_module = False
        # Python-expression drivers run whenever auto-run is on: drop every one that came in, on any new data
        # block, its node tree and its shape keys
        for holder in filter(None, (idb, getattr(idb, 'node_tree', None), getattr(idb, 'shape_keys', None))):
            ad = getattr(holder, 'animation_data', None)
            for fc in list(ad.drivers) if ad else []:
                if fc.driver.type == 'SCRIPTED':
                    ad.drivers.remove(fc)
    return [o for o in dst.objects if o is not None]


def all_ids():
    """Every data block in the file, across all of bpy.data's collections."""
    ids = set()
    for name in dir(bpy.data):
        coll = getattr(bpy.data, name, None)
        if isinstance(coll, bpy.types.bpy_prop_collection) and name not in ('window_managers', 'screens', 'workspaces'):
            try:
                ids.update(x for x in coll if isinstance(x, bpy.types.ID))
            except TypeError:
                pass
    return ids


def missing(img):
    return img is None or (img.source == 'FILE' and not img.packed_file and not os.path.exists(bpy.path.abspath(img.filepath)))


def role_of(path):
    name = os.path.splitext(os.path.basename(path))[0]
    return next((r for r, rx in ROLES if rx.search(name)), None)


def words(s):
    return set(WORD.findall(s.lower())) - NOISE


_checked = {}  # picture file -> why it is skipped (None: it is fine), for the import going on


def too_big(path):
    """Why this picture is not read into Blender, or None when it is fine; said once in the log."""
    if path not in _checked:
        _checked[path] = why = over_limits(path)
        if why:
            print(f'asset shelf: skipped the picture {os.path.basename(path)}: {why}')
    return _checked[path]


def over_limits(path):
    """Which limit a picture file is over, or None. What it unpacks to comes from the file's header, through
    OpenImageIO (Blender ships it; without it only the bytes are checked): every part of the file is added up, since
    a small file can hold many pages or layers, depth slices or channels. A header that cannot be read is a reason
    too: such a file is not handed to Blender to find out."""
    try:
        size = os.path.getsize(path)
    except OSError:
        return 'it cannot be read'
    if size > MAX_PICTURE_BYTES:
        return f'{size >> 20} MB, over the {MAX_PICTURE_BYTES >> 20} MB limit'
    try:
        import OpenImageIO as oiio
    except ImportError:
        return None
    try:
        head = oiio.ImageInput.open(path)
        if head is None:
            return 'its header cannot be read'
        try:
            memory = 0
            for part in range(MAX_PICTURE_PARTS + 1):
                if not head.seek_subimage(part, 0):
                    return None if part else 'its header cannot be read'
                spec = head.spec()
                w, h, d, channels = spec.width, spec.height, max(spec.depth, 1), spec.nchannels
                if w < 1 or h < 1 or channels < 1:
                    return 'its header cannot be read'
                if w * h * d > MAX_PICTURE_PIXELS:
                    return f'{w} x {h} pixels, over the limit of {MAX_PICTURE_PIXELS // 1000000} million'
                # Blender keeps 8-bit channels as bytes and every other kind as 32-bit numbers
                memory += w * h * d * channels * (1 if spec.format.size() == 1 else 4)
                if memory > MAX_PICTURE_MEMORY:
                    return f'it unpacks to over {MAX_PICTURE_MEMORY >> 20} MB (counted up to picture {part + 1} of the file, {channels} channels)'
            return f'more than {MAX_PICTURE_PARTS} pictures in one file'
        finally:
            head.close()
    except Exception:  # noqa: BLE001 - whatever the reader trips over in a broken file
        return 'its header cannot be read'


def has_holes(img):
    """True when the image's alpha is transparent in more than 1% of its pixels (torn cloth, leaves, fences)."""
    try:
        import numpy as np
        if img is None or img.channels < 4 or img.size[0] == 0:
            return False
        if img.size[0] * img.size[1] > MAX_PICTURE_PIXELS:  # a picture that came with the model: not copied out whole
            print(f'asset shelf: {img.name} is too large to look for holes in ({img.size[0]} x {img.size[1]} pixels)')
            return False
        px = np.empty(img.size[0] * img.size[1] * 4, dtype=np.float32)
        img.pixels.foreach_get(px)
        return float((px[3::4] < 0.5).mean()) > 0.01
    except Exception:  # noqa: BLE001 - an image Blender cannot read is not a cut-out
        return False


def numbers(s):
    return {int(x) for x in re.findall(r'\d+', s)}


def wire(m, files, by_role, single, unreal, explicit=None):
    """Plugs the textures that belong to material m into its Principled BSDF: base colour, normal (DirectX for
    Unreal), roughness, metallic, packed ORM/MRA/RMA, emission, opacity. Inputs that already work are left alone."""
    nt = m.node_tree
    bsdf = next((n for n in nt.nodes if n.type == 'BSDF_PRINCIPLED'), None)
    if bsdf is None:
        return []
    mw, mn = words(m.name), numbers(m.name)
    near = {'dir': None}  # the base colour's folder: a pack's variants (with or without ornament) sit in folders side by side

    def score(p):
        name = os.path.basename(p)
        fn = numbers(name)
        # MI_Banners_01 wants T_Banners_01_*, not T_Banners_02_*: a number of the material's counts, another one counts against
        num = 0 if not mn else (1 if mn & fn else (-1 if fn - {0} else 0))
        return (len(mw & words(name)), num, near['dir'] is not None and os.path.dirname(p) == near['dir'])

    def pick(role):
        p = choose(role)
        return None if p and too_big(p) else p

    def choose(role):
        if explicit and role in explicit:
            return explicit[role]
        if explicit and explicit.get('only'):
            return None  # the material's own file said which textures it has: no guessing the rest
        if explicit and role in PACKED and any(r in explicit for r in ('rough', 'metal', *PACKED)):
            return None  # the material's graph already said how roughness and metallic come in
        cands = by_role.get(role, [])
        scored = sorted(((score(p), p) for p in cands), key=lambda x: x[0], reverse=True)
        # with no name in common, a single-material model takes the texture only when the pack has just that one: a
        # pack's other textures (a roof on a bush) look worse than none
        if scored and (scored[0][0][0] > 0 or (single and len(cands) == 1)):
            return scored[0][1]
        return None

    def works(name):
        links = bsdf.inputs[name].links
        if not links:
            return False
        src = links[0].from_node
        while src.type in ('NORMAL_MAP', 'SEPARATE_COLOR'):
            feed = src.inputs['Color'] if src.type == 'NORMAL_MAP' else src.inputs[0]
            if not feed.links:
                return False  # an empty Normal Map / Separate Color node (the FBX importer leaves those) is not a texture
            src = feed.links[0].from_node
        return not (src.type == 'TEX_IMAGE' and missing(src.image))

    def image(path, color=True, x=-700, y=0):
        t = nt.nodes.new('ShaderNodeTexImage')
        t.image = bpy.data.images.load(path, check_existing=True)
        if not color:
            t.image.colorspace_settings.name = 'Non-Color'
        t.location = (bsdf.location.x + x, bsdf.location.y + y)
        return t

    done = []
    if (not works('Base Color') or (explicit and explicit.get('only') and 'base' in explicit)) and (p := pick('base')):
        t = image(p, y=300)
        nt.links.new(t.outputs['Color'], bsdf.inputs['Base Color'])
        done.append('base')
        if explicit and explicit.get('only') and (old := bsdf.inputs['Alpha'].links) and has_holes(t.image):
            nt.links.remove(old[0])  # the importer's alpha came from the texture this one replaces
        if not bsdf.inputs['Alpha'].links and (has_holes(t.image) or any(k in m.name.lower() for k in ('leaf', 'leaves', 'foliage', 'grass', 'plant', 'hair', 'fur', 'fern', 'branch'))):
            # a cut-out (foliage, torn cloth) keeps its mask in the alpha; through Round it is a clean cut, which
            # glTF writes as alphaMode MASK instead of blended glass
            r = nt.nodes.new('ShaderNodeMath')
            r.operation = 'ROUND'
            r.location = (bsdf.location.x - 250, bsdf.location.y - 300)
            nt.links.new(t.outputs['Alpha'], r.inputs[0])
            nt.links.new(r.outputs[0], bsdf.inputs['Alpha'])
            done.append('alpha')
    if (b := bsdf.inputs['Base Color'].links) and b[0].from_node.type == 'TEX_IMAGE' and b[0].from_node.image:
        near['dir'] = os.path.dirname(bpy.path.abspath(b[0].from_node.image.filepath))
    if explicit and explicit.get('only') and 'color' in explicit and 'base' not in explicit and (old := bsdf.inputs['Base Color'].links):
        nt.links.remove(old[0])  # the material's own file says a plain colour: the importer's texture (often not found) goes
    if explicit and 'color' in explicit and not bsdf.inputs['Base Color'].links:
        bsdf.inputs['Base Color'].default_value = explicit['color']  # a material that is only a colour
        done.append('color')
    if (not works('Normal') or (explicit and explicit.get('only') and 'normal' in explicit)) and (p := pick('normal')):
        t = image(p, color=False, x=-900, y=-400)
        nm = nt.nodes.new('ShaderNodeNormalMap')
        nm.location = (bsdf.location.x - 300, bsdf.location.y - 400)
        if unreal:
            nm.convention = 'DIRECTX'  # Unreal's normal maps have green flipped against Blender's
        nt.links.new(t.outputs['Color'], nm.inputs['Color'])
        nt.links.new(nm.outputs['Normal'], bsdf.inputs['Normal'])
        done.append('normal')
    packed = [(r, p) for r in PACKED if (p := pick(r))]
    if not explicit:
        packed = packed[:1]  # by name: the first packed map found
    for role, p in packed:
        if all(works(inp) for inp in PACKED[role].values()):
            continue
        t = image(p, color=False, x=-900, y=0)
        sep = nt.nodes.new('ShaderNodeSeparateColor')
        sep.location = (bsdf.location.x - 400, bsdf.location.y)
        nt.links.new(t.outputs['Color'], sep.inputs['Color'])
        for ch, inp in PACKED[role].items():
            nt.links.new(sep.outputs[{'R': 'Red', 'G': 'Green', 'B': 'Blue'}[ch]], bsdf.inputs[inp])
        done.append(role)
    for role, inp, y in (('rough', 'Roughness', -100), ('metal', 'Metallic', 100)):
        if not works(inp) and (p := pick(role)):
            t = image(p, color=False, y=y)
            nt.links.new(t.outputs['Color'], bsdf.inputs[inp])
            done.append(role)
    if not works('Emission Color') and (p := pick('emit')):
        t = image(p, y=-700)
        nt.links.new(t.outputs['Color'], bsdf.inputs['Emission Color'])
        bsdf.inputs['Emission Strength'].default_value = 1.0
        done.append('emit')
    if not bsdf.inputs['Alpha'].links and (p := pick('opacity')):
        t = image(p, color=False, y=-900)
        nt.links.new(t.outputs['Color'], bsdf.inputs['Alpha'])
        done.append('opacity')
    return done


def drop_outside_images(roots):
    """Before writing a file that embeds images (glTF): every image that is not packed in the source and whose real
    path is outside the asset's own folders, or that is not an image file, is removed. A model can point its textures
    anywhere on the computer, and none of that may end up inside what is exported. Returns how many were dropped."""
    allowed = [os.path.realpath(r) for r in roots if r]
    dropped = 0
    for img in list(bpy.data.images):
        if img.packed_file or img.source not in {'FILE', 'SEQUENCE', 'TILED'}:
            continue
        def within(path):
            r = os.path.realpath(path)
            return any(r == a or r.startswith(a + os.sep) for a in allowed)
        # resolved as Blender loads it: relative to the library file the image came from, when it came from one
        real = os.path.realpath(bpy.path.abspath(img.filepath, library=img.library))
        lib_ok = img.library is None or within(bpy.path.abspath(img.library.filepath))
        inside = lib_ok and within(real)
        if not inside or not real.lower().endswith(IMAGES):
            bpy.data.images.remove(img)
            dropped += 1
    return dropped


def slashes(path):
    return path.replace('\\', '/')


def unity_map(files):
    """Unity's own materials for models unpacked from a .unitypackage: Asset Shelf writes materials.unity.json into the
    unity folder ({model path: {material: {role: path}}, "*": by material name}, paths relative to that folder). None
    when the files did not come from one."""
    out = {}
    for f in files or []:
        d = os.path.dirname(os.path.abspath(f))
        for _ in range(12):  # ponytail: a model sits at most this deep under its unity folder
            m = os.path.join(d, 'materials.unity.json')
            if os.path.isfile(m):
                # a model's key has forward slashes whatever system wrote the map or reads it
                umap = {slashes(k): v for k, v in json.load(open(m)).items()}
                rel = slashes(os.path.relpath(os.path.abspath(f), d))
                root = os.path.realpath(d) + os.sep

                def inside(v):  # the map is from a stranger's package: only images under its own folder
                    real = os.path.realpath(os.path.join(d, v))
                    return real if real.startswith(root) and real.lower().endswith(IMAGES) else None
                for name, roles in {**umap.get('*', {}), **umap.get(rel, {})}.items():
                    if name == '@slots':
                        out[name] = [n if isinstance(n, str) else None for n in roles][:64] if isinstance(roles, list) else None
                        continue
                    out[name] = {r: v for r, v in ((r, v if r == 'color' else inside(v)) for r, v in roles.items()) if v is not None}
                break
            if os.path.dirname(d) == d:
                break
            d = os.path.dirname(d)
    return out or None


def known_materials(files):
    """What is known of the files' materials, beyond their names: the Unity map, then the fixes chosen by eye in the
    review server's material viewer, which a pack keeps in materials.fix.json ({model path: {material: {role: picture}}},
    paths relative to the pack folder; asset-shelf tools/review_fixes.py writes it). A fix wins, role by role."""
    out = unity_map(files) or {}
    for f in files or []:
        d = os.path.dirname(os.path.abspath(f))
        for _ in range(12):  # ponytail: same depth bound as unity_map
            m = os.path.join(d, 'materials.fix.json')
            if os.path.isfile(m):
                root = os.path.realpath(d) + os.sep
                fixes = {slashes(k): v for k, v in json.load(open(m)).items()}  # keys as in unity_map
                for name, roles in fixes.get(slashes(os.path.relpath(os.path.abspath(f), d)), {}).items():
                    for r, v in roles.items():
                        real = os.path.realpath(os.path.join(d, v)) if isinstance(v, str) else ''
                        if r in ('base', 'normal', 'rough') and real.startswith(root) and real.lower().endswith(IMAGES):
                            out.setdefault(name, {})[r] = real
                break
            if os.path.dirname(d) == d:
                break
            d = os.path.dirname(d)
    return out or None


def link_textures(objects, tex_dir, unreal=False, given=None, files=None):
    """given: {material name: {role: texture file, "color": [r, g, b, a]}} known from elsewhere (Unity's own material
    files): it wins over guessing by name. Without it, what known_materials finds for the imported files is used.
    Names are matched without Blender's .001 suffixes, case ignored."""
    given = dict(given or known_materials(files) or {})
    slots = given.pop('@slots', None)
    if slots:  # Unity's prefab gives the mesh with this many slots other materials, slot by slot
        for o in objects:
            if o.type == 'MESH' and len(o.material_slots) == len(slots):
                for i, n in enumerate(slots):
                    if n:
                        m = bpy.data.materials.get(n) or bpy.data.materials.new(n)
                        m.use_nodes = True
                        o.material_slots[i].material = m
    # a material's exact name first: "Wood3" and "Wood3.002" can be two materials of one model; then the name without
    # Blender's suffix, for a record that knows the material under its plain name
    named = {k.lower(): v for k, v in given.items()}
    for k, v in given.items():
        named.setdefault(re.sub(r'\.\d{3}$', '', k).lower(), v)
    return _link_textures(objects, tex_dir, unreal, named)


def _link_textures(objects, tex_dir, unreal, given):
    """Relinks textures whose stored path is from the author's computer, then wires the rest by name: each material
    gets the textures whose names share its words (any, when there is only one material)."""
    if not tex_dir or not os.path.isdir(tex_dir):
        return {}
    _checked.clear()
    files = [os.path.join(d, f) for d, _, fs in os.walk(tex_dir) for f in fs if f.lower().endswith(IMAGES)]
    by_name = {os.path.basename(p).lower(): p for p in files}
    by_role = {}
    for p in files:
        if (r := role_of(p)):
            by_role.setdefault(r, []).append(p)
    mats = {s.material for o in objects for s in o.material_slots if s.material and s.material.node_tree}
    # materials.json (written by the exporter from each material's own graph): material name -> role -> file
    wiring = {}
    try:
        with open(os.path.join(tex_dir, 'materials.json')) as f:
            wiring = {k.lower(): {r: os.path.join(tex_dir, os.path.basename(v)) for r, v in roles.items()
                                  if os.path.isfile(os.path.join(tex_dir, os.path.basename(v)))}
                      for k, roles in json.load(f).items()}
    except (OSError, ValueError, AttributeError):
        pass
    for k, roles in given.items():
        wiring[k] = {**wiring.get(k, {}), **{r: v for r, v in roles.items() if r == 'color' or os.path.isfile(v)}, 'only': True}
    report = {}
    for m in mats:
        for n in m.node_tree.nodes:
            if n.type == 'TEX_IMAGE' and n.image and missing(n.image):
                want = os.path.basename(n.image.filepath.replace('\\', '/')).lower()
                hit = by_name.get(want)
                if not hit and want:
                    # ponytail: packs often ship the texture under a slightly different name (typos, a suffix):
                    # the closest name of the same role, if close enough
                    # and a word in common: "2.png" is not "roof 2.png", "main.png" is not "sky map.png"
                    same = [k for k in by_name if role_of(k) == role_of(want) and words(os.path.splitext(k)[0]) & words(os.path.splitext(want)[0])]
                    close = difflib.get_close_matches(want, same, n=1, cutoff=0.6)
                    hit = by_name[close[0]] if close else None
                if hit and not too_big(hit):
                    n.image.filepath = hit
                    n.image.reload()
            if unreal and n.type == 'NORMAL_MAP':
                n.convention = 'DIRECTX'  # the FBX importer wires Unreal's normal maps as OpenGL
        base_name = re.sub(r'\.\d{3}$', '', m.name).lower()
        report[m.name] = wire(m, files, by_role, single=len(mats) == 1, unreal=unreal, explicit=wiring.get(m.name.lower()) or wiring.get(base_name))
    return report


def run_job(path):
    job = json.load(open(path))
    name = job.get('name') or 'Asset'
    before = set(bpy.data.objects)
    bpy.ops.object.select_all(action='DESELECT')
    for f in job['files']:
        import_file(f)
    new = [o for o in bpy.data.objects if o not in before]
    coll = bpy.data.collections.new(name)
    bpy.context.scene.collection.children.link(coll)
    for o in new:
        for c in list(o.users_collection):
            c.objects.unlink(o)
        coll.objects.link(o)
        o.select_set(True)
    print('asset shelf: materials', link_textures(new, job.get('textures'), unreal=bool(job.get('unreal')), files=job['files']))
    # where the asset came from (source, licence, acquired): kept in the .blend so it travels with the file
    if isinstance(job.get('provenance'), str) and len(job['provenance']) < 4096:
        text = bpy.data.texts.get('AssetShelf provenance') or bpy.data.texts.new('AssetShelf provenance')
        text.write(job['provenance'].replace('\n', ' ') + '\n')
    if new:
        bpy.context.view_layer.objects.active = new[0]
    return name, len(new)


_stuck = set()  # jobs that could not be moved out of the outbox: left alone, not run again every second


def poll():
    box = outbox()
    if os.path.isdir(box):
        for f in sorted(os.listdir(box)):
            if not f.endswith('.json') or f in _stuck:
                continue
            path = os.path.join(box, f)
            to, why = os.path.join(box, 'done'), None
            try:
                name, n = run_job(path)
                print(f'Asset Shelf: imported {name} ({n} objects)')
            except Exception as e:  # a bad job must not stop the bridge
                # kept where the app and the user can find it, beside why it failed; back in the outbox it runs again
                to, why = os.path.join(box, 'failed'), f'{e}\n\n{traceback.format_exc()}'
                print(f'Asset Shelf: {f} failed: {e}. The job and {f[:-5]}.error.txt are in {to}; '
                      f'move the .json back into {box} to try again')
            try:
                os.makedirs(to, exist_ok=True)
                if why:
                    with open(os.path.join(to, f[:-5] + '.error.txt'), 'w', encoding='utf-8') as t:
                        t.write(why[:8000])
                os.replace(path, os.path.join(to, f))
            except OSError as e:  # raising here would end the timer, and with it the bridge
                _stuck.add(f)
                print(f'Asset Shelf: {f} could not be moved to {to}: {e}')
    return 1.0


def register():
    if not bpy.app.timers.is_registered(poll):
        bpy.app.timers.register(poll, first_interval=1.0, persistent=True)


def unregister():
    if bpy.app.timers.is_registered(poll):
        bpy.app.timers.unregister(poll)


if __name__ == '__main__':
    register()
