#!/usr/bin/env python3
"""Index a pack's raw model files (FBX, glTF, OBJ, .blend) with headless Blender.

    index_raw.py --pack <pack>/raw --out <dir>

Archives in <pack>/raw/<format>/ are unpacked beside themselves (<name>.zip -> <name>/), once; one that would unpack
to more than the limits below is left packed and named in the log. Each model file becomes one asset in
<out>/index.json (same layout as the Unreal index), with a preview in <out>/thumbs/.
A folder of 2D pictures that belongs to no model (an interface kit, icons, sprites) is one asset too, pictured by a
contact sheet (needs ImageMagick; .7z, .rar and split zips need 7z).
"""
import argparse, hashlib, json, math, os, re, shutil, subprocess, sys, tempfile, time, zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
MODELS = ('.fbx', '.glb', '.gltf', '.obj', '.blend')
IMAGES = ('.png', '.jpg', '.jpeg', '.tga', '.tif', '.tiff', '.exr', '.webp')

# What unpacking may put on the library's disk. Real packs stay far below these; a crafted archive (a few kilobytes
# that unpack to terabytes, or to millions of files) is stopped by them instead of by a full disk.
UNPACK_TOTAL = 128 << 30   # bytes: all the archives of one pack together, earlier runs' unpacking included
UNPACK_ENTRY = 32 << 30    # bytes: one file of an archive
UNPACK_ENTRIES = 500_000   # files and folders of one archive
LISTING_LINE = 1 << 16     # bytes: one line of 7z's listing (a name and its key); a longer one is no real name
# 7z writes an archive's files itself, so it is watched while it does: the folder is measured every LOOK_EVERY seconds
# at the latest, and the disk's free space is read every second, between two measurings and during one (a large
# folder on a slow share takes long to measure). 7z is stopped without a measuring when the free space has fallen by
# more than the pack may still take plus UNPACK_MARGIN (other programs write to the disk too, and many small files
# take more room than their sizes add up to).
LOOK_EVERY = 5             # seconds
UNPACK_MARGIN = 4 << 30    # bytes
# ImageMagick, per picture: past memory and map it works from files in its temporary folder, up to disk; a picture
# that needs more (a small file can declare billions of pixels) gets no place on the sheet.
MAGICK_LIMITS = (('memory', '1GiB'), ('map', '1GiB'), ('area', '128MP'), ('disk', '8GiB'))


class OverBudget(Exception):
    """An archive is larger than may be unpacked, by what it declares or by what really came out of it."""


def unpack(raw, total=UNPACK_TOTAL, entry=UNPACK_ENTRY, entries=UNPACK_ENTRIES):
    """.zip with Python; .7z, .rar and split zips (.zip + .z01…) with 7z when it is installed. An archive that cannot
    be read is reported and left alone. Symbolic links an archive brought along are removed.
    An archive over the limits is skipped and nothing of it is kept. It is judged three times: by the sizes it
    declares, before anything is written; while it is written (a declared size can be wrong); and by what is on disk
    at the end. The total is the pack's, not one run's: what earlier runs unpacked is taken off it first, so a pack
    that is indexed again and again (or an archive inside an archive, which waits for the next run) gets no more."""
    archives, held, inside = [], set(), None
    for d, _, files in os.walk(raw):  # top-down: a folder comes before what is in it
        if not (inside and d.startswith(inside + os.sep)):
            inside = d if d in held else None
        for f in files:
            src = os.path.join(d, f)
            dest, ext = os.path.splitext(src)
            if ext.lower() not in ('.zip', '.7z', '.rar'):
                continue
            if not os.path.isdir(dest):
                archives.append(src)
            elif not inside:  # unpacked before; one inside another unpacked folder is counted with that one
                held.add(dest)
    left = total
    if archives:  # nothing to unpack: nothing to measure either
        for folder in held:
            try:
                left -= on_disk(folder, left, left, math.inf)[0]
            except OverBudget:
                left = 0
                break
            except OSError as e:  # the room that is left is not known: nothing more is unpacked this time
                print(f'nothing unpacked: {os.path.relpath(folder, raw)} could not be measured ({type(e).__name__})')
                return
    for src in archives:
        f = os.path.basename(src)
        dest, ext = os.path.splitext(src)
        if os.path.isdir(dest):  # a.zip beside a.7z: the first of them made the folder
            continue
        part = dest + '.part'
        shutil.rmtree(part, ignore_errors=True)  # a fresh folder: nothing in it to write through
        try:
            if ext.lower() == '.zip' and not os.path.exists(dest + '.z01'):
                unzip(src, part, left, entry, entries)
            elif shutil.which('7z'):
                declared = plain_archive(src, entries)
                if declared is None:
                    print('not unpacked (it holds links or paths that lead outside):', f)
                    continue
                fits(*declared, left, entry, entries)
                un7z(src, part, left, entry, entries)
            else:
                print('not unpacked (7z is not installed):', f)
                continue
            size, links = on_disk(part, left, entry, entries)
        except OverBudget as e:
            print(f'not unpacked (over the size limit: {e}):', f)
            clear(part)
            continue
        except Exception as e:
            print(f'not unpacked: {f} ({type(e).__name__})')
            clear(part)
            continue
        if links:
            print('not unpacked (it brought links along):', f)  # whatever the listing said: nothing of it is kept
            shutil.rmtree(part, ignore_errors=True)
            continue
        left -= size
        os.rename(part, dest)


def fits(count, size, biggest, left, entry, entries):
    """Raises OverBudget when this many files and folders, this many bytes in all or a file this large is over the
    limits (left: the bytes the pack may still take)."""
    if count > entries:
        raise OverBudget(f'more than {entries:,} files and folders')
    def amount(n):
        return f'{n / 2 ** 30:.1f} GiB' if n >= 2 ** 30 else f'{n:,} bytes'
    if biggest > entry:
        raise OverBudget(f'a file of more than {amount(entry)}')
    if size > left:
        raise OverBudget(f'more than the {amount(left)} this pack may still take')


def within(path, raw):
    """An asset's path in the index: under the pack's raw folder, with '/' on every system, so an index made on
    Windows reads the same on Linux (and its pictures, named after this path, are found)."""
    return os.path.relpath(path, raw).replace(os.sep, '/')


def on_disk(folder, left, entry, entries, meanwhile=None):
    """What a folder really holds, links not followed: (bytes, whether a link is among it). Raises OverBudget as soon
    as it is seen to be over the limits, so a huge tree is not walked to its end. meanwhile is called once a second
    for as long as the walk goes on: what its caller must not leave undone for the length of a walk."""
    count = size = 0
    links = False
    todo = [folder]
    called = time.monotonic()
    while todo:
        with os.scandir(todo.pop()) as found:
            for e in found:
                count += 1
                n = 0
                if e.is_symlink():
                    links = True
                elif e.is_dir(follow_symlinks=False):
                    todo.append(e.path)
                else:
                    # asked of the file itself: Windows lists a file that is still being written with an old size
                    n = os.lstat(e.path).st_size
                    size += n
                fits(count, size, n, left, entry, entries)
                if meanwhile and time.monotonic() - called >= 1:
                    meanwhile()
                    called = time.monotonic()
    return size, links


def unzip(src, part, left, entry, entries):
    """A .zip: the sizes it declares first, then its files."""
    with zipfile.ZipFile(src) as z:
        sizes = [i.file_size for i in z.infolist()]
        fits(len(sizes), sum(sizes), max(sizes, default=0), left, entry, entries)
        write_zip(z, part, left, entry, entries)


def write_zip(z, part, left, entry, entries):
    """Writes an open .zip into the new folder `part`, counting every byte and folder as it goes: what an archive
    declares can be wrong. As extractall does, absolute and '..' parts of a name are dropped, so nothing lands
    outside."""
    root = os.path.abspath(part)
    os.makedirs(root)
    folders, count, size = set(), 0, 0
    for i in z.infolist():
        parts = [p for p in re.split(r'[\\/]', i.filename) if p not in ('', '.', '..')]
        if os.name == 'nt':  # what Windows does not take in a name (a ':' could also name another drive)
            parts = [q for q in (re.sub(r'[:<>|"?*]', '_', p).rstrip('. ') for p in parts) if q]
        if not parts:
            continue
        dst = os.path.join(root, *parts)
        folder = dst if i.is_dir() else os.path.dirname(dst)
        count += not i.is_dir()
        d = folder
        while len(d) > len(root) and d not in folders:  # the folders a deep name brings along count too
            folders.add(d)
            d = os.path.dirname(d)
        fits(count + len(folders), size, 0, left, entry, entries)
        os.makedirs(folder, exist_ok=True)
        if i.is_dir():
            continue
        with z.open(i) as data, open(dst, 'wb') as out:
            n = 0
            while chunk := data.read(1 << 20):
                n += len(chunk)
                size += len(chunk)
                fits(count + len(folders), size, n, left, entry, entries)
                out.write(chunk)


def free_bytes(folder):
    """Free space on the disk the folder is on; None when the system cannot tell."""
    try:
        return shutil.disk_usage(folder).free
    except OSError:
        return None


def clear(folder):
    """Deletes the folder an unpacker was stopped in; whether it is gone. On Windows a file stays taken for a moment
    after the process that wrote it has ended (0.8 s was seen), so it is tried for five seconds there; what is left
    then goes when the archive is tried again."""
    for _ in range(50 if os.name == 'nt' else 1):
        shutil.rmtree(folder, ignore_errors=True)
        if not os.path.exists(folder):
            return True
        time.sleep(0.1)
    return False


def job_of(p):
    """Windows: puts a process that was started suspended into a job object of its own and lets it run. Returns what
    ends it and everything it has started, at once, and waits until they are gone (so their files can be deleted).
    '7z' can be a launcher there (Chocolatey's, Scoop's) that starts the real 7z.exe: ending only the launcher
    leaves 7z writing, and taskkill /T takes seconds to act, in which 7z writes on. The job also ends them when
    this tool dies. Where the job cannot be set up, 7z is not started at all: it would run without a way to stop it."""
    import ctypes
    c = ctypes

    class Basic(c.Structure):  # JOBOBJECT_BASIC_LIMIT_INFORMATION
        _fields_ = [('process_time', c.c_int64), ('job_time', c.c_int64), ('flags', c.c_uint32),
                    ('least', c.c_size_t), ('most', c.c_size_t), ('processes', c.c_uint32), ('affinity', c.c_size_t),
                    ('priority', c.c_uint32), ('scheduling', c.c_uint32)]

    class Extended(c.Structure):  # JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        _fields_ = [('basic', Basic), ('io', c.c_uint64 * 6), ('memory', c.c_size_t * 4)]
    k = c.WinDLL('kernel32', use_last_error=True)
    k.CreateJobObjectW.restype = c.c_void_p
    limits = Extended()
    limits.basic.flags = 0x2000  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    job, h = c.c_void_p(k.CreateJobObjectW(None, None)), c.c_void_p(int(p._handle))
    if not (job and k.SetInformationJobObject(job, 9, c.byref(limits), c.sizeof(limits))
            and k.AssignProcessToJobObject(job, h) and c.WinDLL('ntdll').NtResumeProcess(h) == 0):
        error = c.get_last_error()
        p.kill()  # it has not run yet, or not been let run
        p.wait()
        if job:
            k.CloseHandle(job)
        raise OSError(f'7z could not be put where it can be stopped (Windows error {error}), so it was not run')

    def end():
        k.TerminateJobObject(job, 1)  # fails only when all of them have ended already, which the count below tells
        info = (c.c_uint32 * 12)()  # JOBOBJECT_BASIC_ACCOUNTING_INFORMATION; [10] is ActiveProcesses
        until = time.monotonic() + 10
        try:
            while True:
                if not k.QueryInformationJobObject(job, 1, info, 48, None):
                    raise OSError(f'7z may still be running: its job cannot be read (Windows error {c.get_last_error()})')
                if not info[10]:
                    return
                if time.monotonic() > until:
                    raise OSError('7z is still running ten seconds after it was ended')
                time.sleep(0.02)
        finally:
            k.CloseHandle(job)  # ends what is left, too
    return end


def un7z(src, part, left, entry, entries, first=1, most=LOOK_EVERY, margin=UNPACK_MARGIN, free=free_bytes):
    """7z writes the files itself, so the folder is looked at while it works (first after `first` seconds): an
    archive that turns out larger than it declared, or that declared nothing (a bare compressed stream has no size
    in its listing), is stopped then, not by a full disk. A look walks the whole folder, which takes long on a large
    one: the wait for the next look grows with the time the last one took, up to `most` seconds and no further, and
    all the while, between the looks and during each, the disk's free space is read once a second, which costs
    nothing: fallen by more than `left` and `margin` since 7z started, it stops 7z at once."""
    where = os.path.dirname(os.path.abspath(part))
    before = free(where)

    def filling():
        now = free(where)
        if before is not None and now is not None and before - now > left + margin:
            raise OverBudget('the disk filled up faster than this pack may take')
    nt = os.name == 'nt'
    p = subprocess.Popen(['7z', 'x', '-aos', '-bd', '-o' + part, src], stdout=subprocess.DEVNULL, stdin=subprocess.DEVNULL,
                         creationflags=4 if nt else 0)  # 4: CREATE_SUSPENDED, job_of lets it run
    end = job_of(p) if nt else None  # raises with 7z ended
    try:
        pause, looked = first, time.monotonic()
        while True:
            try:
                if p.wait(timeout=min(1, pause)):
                    raise subprocess.CalledProcessError(p.returncode, '7z')
                return
            except subprocess.TimeoutExpired:
                pass
            filling()
            if time.monotonic() - looked < pause:
                continue
            began = time.monotonic()
            if os.path.isdir(part):
                on_disk(part, left, entry, entries, filling)  # a look can take longer than 7z may go unwatched
            looked = time.monotonic()
            # looking takes a twentieth of the time, unless that would leave 7z unwatched for longer than `most`
            pause = min(most, max(first, 20 * (looked - began)))
    finally:
        if end:
            end()  # also when 7z ended by itself: the job's handle is closed there
        if p.poll() is None:
            p.kill()
        p.wait()


def plain_archive(src, entries=UNPACK_ENTRIES):
    """What 7z lists in an archive, as (entries, bytes in all, largest file), when it lists only ordinary files and
    folders with relative paths; None for an archive with a symbolic or hard link, an absolute path or a '..' part,
    which could write outside its folder and is refused. The listing is read line by line and given up at more than
    `entries` (OverBudget): a crafted archive can list more than fits in memory."""
    count = size = biggest = 0
    p = subprocess.Popen(['7z', 'l', '-slt', '-ba', src], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, stdin=subprocess.DEVNULL)
    try:
        for raw in iter(lambda: p.stdout.readline(LISTING_LINE), b''):
            if not raw.endswith(b'\n') and len(raw) >= LISTING_LINE:
                return None
            line = re.sub(r'\r?\n$', '', raw.decode(errors='replace'))
            if re.search(r'[\x00-\x1f\x7f\x85\u2028\u2029]', line):
                return None  # a control character in a name could fake a line of this listing
            k, _, v = line.partition(' = ')
            v = v.strip()
            if k == 'Path':
                count += 1
                if count > entries:
                    raise OverBudget(f'more than {entries:,} files and folders')
                if v.startswith(('/', '\\')) or re.match(r'[A-Za-z]:', v) or '..' in re.split(r'[\\/]', v):
                    return None
            if k in ('Symbolic Link', 'Hard Link') and v:
                return None
            mode = k == 'Attributes' and re.search(r'(?:^|\s)(\S)[rwxsStT-]{9}(?:\s|$)', v)
            if mode and mode.group(1) not in '-d':
                return None  # a Unix type other than file or folder: a link, a device, a pipe
            if k == 'Size' and v.isdigit():
                size += int(v)
                biggest = max(biggest, int(v))
        return None if p.wait() else (count, size, biggest)
    finally:
        if p.poll() is None:
            p.kill()
        p.stdout.close()
        p.wait()


def write_json(path, data):
    """Whole or not at all: a run killed half-way leaves the file as it was, not half a file that then counts as
    written."""
    with open(path + '.part', 'w') as f:
        json.dump(data, f, indent=1)
    os.replace(path + '.part', path)


def one_format(models):
    """Packs often ship each model in several formats (FBX, OBJ, glTF): keep one per model name, the best one."""
    rank = {e: i for i, e in enumerate(('.fbx', '.blend', '.glb', '.gltf', '.obj'))}
    groups = {}
    for p in models:
        groups.setdefault(os.path.splitext(os.path.basename(p))[0].lower(), []).append(p)
    keep = []
    for ps in groups.values():
        best = min(rank[os.path.splitext(p)[1].lower()] for p in ps)
        keep += [p for p in ps if rank[os.path.splitext(p)[1].lower()] == best]
    return sorted(keep)


def materials(raw, out, images):
    """A pack of texture maps and no model (a material from ambientCG or Poly Haven): each folder of maps is one
    material asset, pictured by the pack's cover when it has one."""
    by_dir = {}
    for p in images:
        by_dir.setdefault(os.path.dirname(p), []).append(p)
    cover = next((os.path.join(out, c) for c in ('cover.png', 'cover.jpg') if os.path.exists(os.path.join(out, c))), None)
    found = []
    for d, maps in sorted(by_dir.items()):
        rel = within(d, raw)
        a = {'path': rel, 'package': rel, 'name': os.path.basename(os.path.dirname(raw)) if rel in ('.', 'textures', 'material') else os.path.basename(d),
             'class': 'Material', 'source': 'raw', 'format': 'maps', 'tags': {'Maps': str(len(maps))}, 'deps': [], 'soft': [], 'refs': []}
        if cover:
            name = hashlib.md5(rel.encode()).hexdigest() + os.path.splitext(cover)[1]
            os.makedirs(os.path.join(out, 'thumbs'), exist_ok=True)
            with open(cover, 'rb') as src, open(os.path.join(out, 'thumbs', name), 'wb') as dst:
                dst.write(src.read())
            a['thumb'] = 'thumbs/' + name
        found.append(a)
    return found


CODERS = {'.png': 'png', '.jpg': 'jpeg', '.jpeg': 'jpeg', '.tga': 'tga', '.tif': 'tiff', '.tiff': 'tiff', '.exr': 'exr', '.webp': 'webp'}
MAPS = re.compile(r'normal|_nor|rough|metal|displace|height|_ao|occlusion|base_?colou?r|albedo|diffuse|_arm', re.I)


def is_material(maps):
    """A folder of texture maps (a few files, at least two named like maps) rather than a folder of 2D art."""
    return len(maps) <= 24 and sum(bool(MAPS.search(os.path.basename(p))) for p in maps) >= 2


def sheets(raw, out, images, models, size):
    """2D art (interface kits, icons, sprites, backgrounds): each folder of pictures is one asset, pictured by a contact
    sheet of up to 16 of them. A folder beside or above a model is that model's textures and is left out."""
    by_dir, near_model = {}, set()
    for p in images:
        by_dir.setdefault(os.path.dirname(p), []).append(p)
    for m in models:
        d = os.path.dirname(m)
        while len(d) >= len(raw):
            near_model.add(d)
            d = os.path.dirname(d)
    magick = shutil.which('magick')  # ponytail: ImageMagick makes the sheets; without it the assets have no picture
    tmp = None
    if magick:
        try:
            tmp = scratch()
        except OSError as e:  # a full or read-only home. Not the system's temporary folder instead: that can be memory
            print(f'no contact sheets: no work folder under ~/.cache/asset-shelf ({type(e).__name__})')
            magick = None
    found = []
    for d, pics in sorted(by_dir.items()):
        if d in near_model or os.path.dirname(d) in near_model or (not models and is_material(pics)):
            continue
        rel = within(d, raw)
        parts = rel.split('/')
        a = {'path': rel, 'package': rel, 'name': ' / '.join(parts[-2:]) if len(parts) > 2 else parts[-1], 'class': 'Texture2D',
             'source': 'raw', 'format': 'pictures', 'tags': {'Pictures': str(len(pics))}, 'deps': [], 'soft': [], 'refs': []}
        thumb = os.path.join(out, 'thumbs', hashlib.md5(rel.encode()).hexdigest() + '.png')
        if magick and sheet(magick, pics[::max(1, len(pics) // 16)][:16], thumb, size, tmp):
            a['thumb'] = 'thumbs/' + os.path.basename(thumb)
        found.append(a)
    return found


def scratch():
    """Where ImageMagick's temporary files go: a folder on disk under the app's cache (the system's temporary folder
    is often memory). What a killed run left there more than a day ago is removed."""
    root = os.path.join(os.path.expanduser('~'), '.cache', 'asset-shelf', 'tmp')
    os.makedirs(root, exist_ok=True)
    with os.scandir(root) as found:
        for e in found:
            try:
                old = e.name.startswith('sheet-') and time.time() - e.stat(follow_symlinks=False).st_mtime > 86400
            except OSError:  # another run took it away meanwhile
                continue
            if old:
                shutil.rmtree(e.path, ignore_errors=True)
    return root


def sheet(magick, pics, thumb, size, root, limits=MAGICK_LIMITS):
    """One picture at a time is shrunk to a cell (a 10,000-pixel background must not sit in memory 16 times over),
    then the cells are laid out in a square grid. The work files are in a folder of their own under `root`, gone
    when the sheet is made or given up. A work folder that cannot be made or used (a full disk) costs the picture
    and one line in the log, never the pack's index."""
    n = max(1, math.ceil(math.sqrt(len(pics))))
    cell = size // n
    limits = [x for kind, most in limits for x in ('-limit', kind, most)]
    made = False
    try:
        with tempfile.TemporaryDirectory(prefix='sheet-', dir=root) as tmp:
            env = dict(os.environ, MAGICK_TEMPORARY_PATH=tmp, TMPDIR=tmp)

            def run(args):
                try:
                    return subprocess.run(args, capture_output=True, timeout=120, env=env).returncode == 0
                except (subprocess.TimeoutExpired, OSError):  # too slow, or ImageMagick did not start: the picture
                    return False                                # loses its place, not the pack its index
            cells = []
            for i, p in enumerate(pics):
                c = os.path.join(tmp, f'{i:02d}.png')
                coder = CODERS.get(os.path.splitext(p)[1].lower())
                if not coder:
                    continue
                # the decoder is named from the file's extension: ImageMagick must not guess one from the file's content
                if run([magick, *limits, f'{coder}:{p}[0]', '-thumbnail', f'{cell}x{cell}', '-background', 'none', '-gravity', 'center',
                        '-extent', f'{cell}x{cell}', c]) and os.path.exists(c):
                    cells.append(c)
            made = bool(cells) and run([magick, 'montage', *limits, *cells, '-tile', f'{n}x{n}', '-geometry', '+0+0', '-background',
                                        '#777777', thumb]) and os.path.exists(thumb)
    except OSError as e:
        print(f'contact sheet: trouble with the work folder under {root} ({type(e).__name__})')
    return made


def main():
    a = argparse.ArgumentParser()
    a.add_argument('--pack', required=True, help='the pack\'s raw folder')
    a.add_argument('--out', required=True)
    a.add_argument('--blender', default='blender')
    a.add_argument('--size', type=int, default=256)
    o = a.parse_args()
    raw, out = os.path.abspath(o.pack), os.path.abspath(o.out)
    unpack(raw)
    os.makedirs(os.path.join(out, 'thumbs'), exist_ok=True)
    models, images = [], []
    seen = 0  # every file of the pack, so the app can tell a pack shown only in part
    for d, _, files in os.walk(raw):
        seen += len(files)
        for f in sorted(files):
            p = os.path.join(d, f); ext = os.path.splitext(f)[1].lower()
            if ext in MODELS and not f.endswith('.blend1'):
                models.append(p)
            elif ext in IMAGES:
                images.append(p)
    models = one_format(models)
    jobs = []
    for p in models:
        rel = within(p, raw)
        name = hashlib.md5(rel.encode()).hexdigest() + '.png'
        jobs.append({'file': rel, 'abs': p, 'thumb': os.path.join(out, 'thumbs', name)})
    job = os.path.join(out, 'blender_job.json')
    res = os.path.join(out, 'blender_result.json')
    results = []
    while len(results) < len(jobs):  # a fresh Blender every 50 models: its memory grows over a long pack
        batch = jobs[len(results):len(results) + 50]
        json.dump({'files': batch, 'images': images, 'size': o.size, 'out': res}, open(job, 'w'))
        if os.path.exists(res):
            os.remove(res)
        subprocess.run([o.blender, '-b', '--factory-startup', '--disable-autoexec', '-P',
                        os.path.join(HERE, 'blender_raw.py'), '--', job], stdout=subprocess.DEVNULL)
        done = json.load(open(res)) if os.path.exists(res) else []
        results += done
        if len(done) < len(batch):  # Blender died (crash, out of memory) on the next file: that file is lost, not the pack
            results.append({'file': batch[len(done)]['file'], 'error': 'Blender stopped on this file'})
    assets = []
    for j, r in zip(jobs, results):
        fmt = os.path.splitext(j['file'])[1][1:].lower()
        a = {'path': j['file'], 'package': j['file'], 'name': os.path.splitext(os.path.basename(j['file']))[0],
             'class': 'SkeletalMesh' if r.get('rigged') else 'StaticMesh', 'source': 'raw', 'format': fmt,
             'tags': {}, 'deps': [], 'soft': [], 'refs': []}
        if 'error' in r:
            a['error'] = r['error']
        else:
            a['tags'] = {'Triangles': str(r['triangles']), 'ApproxSize': 'x'.join(map(str, r['size'])),
                         'Meshes': str(r['meshes']), 'Animations': str(r['animations'])}
            if os.path.exists(j['thumb']):
                a['thumb'] = 'thumbs/' + os.path.basename(j['thumb'])
        assets.append(a)
    # a material's own .blend (ambientCG ships one) holds no mesh: it is not a model, and its folder is a material
    assets = [a for a in assets if 'no meshes' not in a.get('error', '')]
    if not assets:
        by_dir = {}
        for p in images:
            by_dir.setdefault(os.path.dirname(p), []).append(p)
        assets = materials(raw, out, [p for ps in by_dir.values() if is_material(ps) for p in ps])
    assets += sheets(raw, out, images, models, o.size)
    write_json(os.path.join(out, 'index.json'), {'source': 'raw', 'files_seen': seen, 'assets': assets})
    for f in (job, res):
        if os.path.exists(f):
            os.remove(f)
    print(f'{len(assets)} raw assets, {sum("thumb" in a for a in assets)} pictures ->', out)


def _check():
    """Offline, with made-up archives and tiny limits, in a scratch folder on disk that is removed at the end."""
    import bz2, contextlib, io, struct, zlib
    got = one_format(['a/Tree.fbx', 'b/Tree.obj', 'c/Tree.gltf', 'a/Rock.obj', 'x/Bush.FBX', 'y/Bush.fbx'])
    assert got == ['a/Rock.obj', 'a/Tree.fbx', 'x/Bush.FBX', 'y/Bush.fbx'], got
    root = os.path.join(os.path.expanduser('~'), '.cache', 'asset-shelf', 'scratch', 'index-raw-check')
    shutil.rmtree(root, ignore_errors=True)
    skipped = []

    def put(z, name, data):
        i = zipfile.ZipInfo(name)
        i.compress_type, i.external_attr = zipfile.ZIP_DEFLATED, 0o100644 << 16  # an ordinary file, as real archives say
        z.writestr(i, data)

    def case(name, entries, limits, seven=False):
        """One archive in a pack of its own, unpacked with these limits: (the unpacked folder, what the log said).
        seven: a .z01 beside the .zip makes it 7z's to unpack."""
        raw = os.path.join(root, name, 'raw')
        os.makedirs(raw)
        with zipfile.ZipFile(os.path.join(raw, 'a.zip'), 'w') as z:
            for n, data in entries:
                put(z, n, data)
        if seven:
            open(os.path.join(raw, 'a.z01'), 'wb').close()
        return run(raw, limits)

    def run(raw, limits):
        said = io.StringIO()
        with contextlib.redirect_stdout(said):
            unpack(raw, **limits)
        assert not os.path.exists(os.path.join(raw, 'a.part')), 'what was unpacked of a refused archive must be removed'
        return os.path.join(raw, 'a'), said.getvalue()

    roomy = {'total': 10_000, 'entry': 1_000, 'entries': 5}
    sevens = (False, True) if shutil.which('7z') else (False,)
    if len(sevens) == 1:
        skipped.append('7z is not installed: its unpacking was not checked')
    # stand-ins that tell what was started: the writers (an archive refused by what it declares must never reach
    # them), every program (none may be left running), and for one sheet ImageMagick itself
    real = {'write_zip': write_zip, 'un7z': un7z, 'Popen': subprocess.Popen, 'run': subprocess.run, 'which': shutil.which}
    home = {k: os.environ.get(k) for k in ('HOME', 'USERPROFILE')}
    wrote, started = [], []

    def writer(name):
        def stand_in(*a, **k):
            wrote.append(name)
            return real[name](*a, **k)
        return stand_in

    def popen(*a, **k):
        started.append(real['Popen'](*a, **k))
        return started[-1]
    globals().update(write_zip=writer('write_zip'), un7z=writer('un7z'))
    subprocess.Popen = popen
    try:
        for seven in sevens:
            t = '7' if seven else ''
            del wrote[:]
            dest, said = case('fits' + t, [('m/tree.fbx', b'x' * 900), ('m/tex/bark.png', b'y' * 900)], roomy, seven)
            assert open(os.path.join(dest, 'm', 'tree.fbx'), 'rb').read() == b'x' * 900 and not said, said
            assert wrote == ['un7z' if seven else 'write_zip'], wrote
            for name, entries in (('entry', [('big.bin', b'x' * 1_001)]),
                                  ('total', [(f'{i}.bin', b'x' * 900) for i in range(5)]),
                                  ('count', [(f'{i}.txt', b'') for i in range(6)]),
                                  ('deep', [('a/b/c/d/e/f.txt', b'')])):  # one entry, six files and folders
                limits = dict(roomy, total=4_000) if name == 'total' else roomy
                del wrote[:]
                dest, said = case(name + t, entries, limits, seven)
                assert not os.path.exists(dest) and 'over the size limit' in said, (name, seven, said)
                # what an archive declares is judged first: nothing of it is written. Only the deep name declares
                # less than it brings, and is caught while or after it is written
                assert bool(wrote) == (name == 'deep'), (name, seven, wrote)
            # a size that lies: 200,000 bytes declared as 10. Nothing past the limits may stay
            raw = os.path.join(root, 'lie' + t, 'raw')
            os.makedirs(raw)
            with zipfile.ZipFile(os.path.join(raw, 'a.zip'), 'w') as z:
                put(z, 'big.bin', b'\0' * 200_003)
            data = open(os.path.join(raw, 'a.zip'), 'rb').read()
            assert data.count(struct.pack('<I', 200_003)) == 2  # in the file's own header and in the directory
            open(os.path.join(raw, 'a.zip'), 'wb').write(data.replace(struct.pack('<I', 200_003), struct.pack('<I', 10)))
            if seven:
                open(os.path.join(raw, 'a.z01'), 'wb').close()
            if seven:
                print('(next, 7z gives up on the archive with a false size)', flush=True)
            dest, said = run(raw, roomy)
            assert not os.path.exists(dest) or on_disk(dest, 1_000, 1_000, 5), said
            # a name that tries to leave the folder: Python drops those parts, 7z's archives are refused whole
            for name, bad in (('up' + t, '../../away'), ('rooted' + t, os.path.join(root, 'rooted' + t, 'away'))):
                dest, said = case(name, [(bad, b'x'), ('in/ok.txt', b'x')], dict(roomy, entries=99), seven)
                assert not os.path.exists(os.path.join(root, name, 'away')), 'written outside the folder'
                assert os.path.exists(os.path.join(dest, 'in', 'ok.txt')) != seven and seven == ('lead outside' in said), said
        # the pack's archives share the total: the second one does not fit any more
        raw = os.path.join(root, 'shared', 'raw')
        os.makedirs(raw)
        for name in ('a', 'b'):
            with zipfile.ZipFile(os.path.join(raw, name + '.zip'), 'w') as z:
                put(z, 'x.bin', b'x' * 600)
        said = io.StringIO()
        with contextlib.redirect_stdout(said):
            unpack(raw, total=1_000, entry=1_000, entries=5)
        assert [n for n in os.listdir(raw) if '.' not in n] in (['a'], ['b']) and 'over the size limit' in said.getvalue(), os.listdir(raw)
        # and so do the runs: indexing the pack again does not unpack what did not fit the first time
        for again in range(2):
            said = io.StringIO()
            with contextlib.redirect_stdout(said):
                unpack(raw, total=1_000, entry=1_000, entries=5)
            assert len([n for n in os.listdir(raw) if '.' not in n]) == 1 and 'over the size limit' in said.getvalue(), os.listdir(raw)
        # an archive inside an archive waits for the next run, and finds the room the outer one left, no more
        raw = os.path.join(root, 'nested', 'raw')
        os.makedirs(raw)
        inner = io.BytesIO()
        with zipfile.ZipFile(inner, 'w') as z:
            put(z, 'x.bin', b'x' * 600)
        with zipfile.ZipFile(os.path.join(raw, 'a.zip'), 'w') as z:
            put(z, 'x.bin', b'x' * 600)
            put(z, 'in/b.zip', inner.getvalue())
        for again in range(2):
            said = io.StringIO()
            with contextlib.redirect_stdout(said):
                unpack(raw, total=1_000, entry=1_000, entries=5)
            assert os.path.exists(os.path.join(raw, 'a', 'in', 'b.zip')) and not os.path.exists(os.path.join(raw, 'a', 'in', 'b')), again
            assert ('over the size limit' in said.getvalue()) == (again == 1), said.getvalue()
        with contextlib.redirect_stdout(io.StringIO()):
            unpack(raw, total=2_000, entry=1_000, entries=5)  # with room for both it is unpacked
        assert os.path.getsize(os.path.join(raw, 'a', 'in', 'b', 'x.bin')) == 600
        # what the inner one unpacked is counted once, with the outer folder: a third archive still fits. And two
        # archives of one name make one folder (the second finds it there)
        for name in ('c.zip', 'c.7z'):
            with zipfile.ZipFile(os.path.join(raw, name), 'w') as z:
                put(z, 'x.bin', b'x' * 600)
        said = io.StringIO()
        with contextlib.redirect_stdout(said):
            unpack(raw, total=2_000, entry=1_000, entries=5)
        assert os.path.getsize(os.path.join(raw, 'c', 'x.bin')) == 600 and 'over the size limit' not in said.getvalue(), said.getvalue()
        assert not os.path.exists(os.path.join(raw, 'c.part'))
        # what is really written counts, whatever was declared: the writers and the look at the disk stop on their own
        raw = os.path.join(root, 'real')
        os.makedirs(raw)
        with zipfile.ZipFile(os.path.join(raw, 'a.zip'), 'w') as z:
            put(z, 'big.bin', b'x' * 3_000)
        for limits in ((1_000, 9_000, 5), (9_000, 1_000, 5)):
            with zipfile.ZipFile(os.path.join(raw, 'a.zip')) as z:
                try:
                    write_zip(z, os.path.join(raw, 'w'), *limits)
                    raise AssertionError('more was written than allowed')
                except OverBudget:
                    assert os.path.getsize(os.path.join(raw, 'w', 'big.bin')) <= 1_000
            shutil.rmtree(os.path.join(raw, 'w'))
        with zipfile.ZipFile(os.path.join(raw, 'deep.zip'), 'w') as z:
            put(z, 'a/b/c/d/e/f.txt', b'')
        with zipfile.ZipFile(os.path.join(raw, 'deep.zip')) as z:
            try:
                write_zip(z, os.path.join(raw, 'w'), 9_000, 9_000, 3)
                raise AssertionError('more folders were made than allowed')
            except OverBudget:
                assert os.listdir(os.path.join(raw, 'w')) == []
        if len(sevens) == 2:
            un7z(os.path.join(raw, 'a.zip'), os.path.join(raw, 's'), 1_000, 1_000, 5)
            for limits in ((1_000, 9_000, 5), (9_000, 1_000, 5), (9_000, 9_000, 0)):
                try:
                    on_disk(os.path.join(raw, 's'), *limits)
                    raise AssertionError('more is on disk than allowed')
                except OverBudget:
                    pass
            assert on_disk(os.path.join(raw, 's'), 9_000, 9_000, 5) == (3_000, False)
            assert plain_archive(os.path.join(raw, 'a.zip')) == (1, 3_000, 3_000)
            try:
                plain_archive(os.path.join(raw, 'a.zip'), 0)
                raise AssertionError('the listing was read past the limit')
            except OverBudget:
                pass
            if os.name != 'nt':  # making a link there needs a right most accounts do not have
                os.symlink('big.bin', os.path.join(raw, 's', 'link'))
                assert on_disk(os.path.join(raw, 's'), 9_000, 9_000, 5) == (3_000, True)
            # a name longer than one line of the listing is read: its end ('../x' here) would pass unseen as a line
            # of its own, so the archive is refused
            with zipfile.ZipFile(os.path.join(raw, 'long.zip'), 'w') as z:
                put(z, 'a' * (LISTING_LINE - len('Path = ') - 1) + '/../x', b'x')
            assert plain_archive(os.path.join(raw, 'long.zip')) is None
            # an archive that declares no size at all: a bare bzip2 stream, 1 GiB of zeros in 3 KB. Only the look at
            # the folder while 7z writes can stop it, and 7z must not be left running
            src, part = os.path.join(raw, 'stream.7z'), os.path.join(raw, 'stream.part')
            open(src, 'wb').write(bz2.compress(bytes(16 << 20)) * 64)
            assert plain_archive(src) == (0, 0, 0)
            try:
                real['un7z'](src, part, 1 << 20, 1 << 20, 5, first=0.05)
                raise AssertionError('7z wrote an archive larger than allowed to its end')
            except OverBudget:
                pass
            assert on_disk(part, 1 << 30, 1 << 30, 5)[0] < 512 << 20, 'it was not stopped while it wrote'
            assert clear(part), 'what the stopped 7z wrote could not be deleted: is it still running?'
        # How 7z is watched, with a stand-in for 7z that never ends by itself: only the watching can stop it.
        # A look at a large folder takes long, and the wait for the next one grew with it without a ceiling (twenty
        # times as long: 4 s after each look here), all of it time in which nothing was measured. Now a wait ends
        # after `most` seconds at the latest.
        def never_ends(*a, **k):
            started.append(real['Popen']([sys.executable, '-I', '-c', 'import time; time.sleep(300)'], stdout=subprocess.DEVNULL, stdin=subprocess.DEVNULL))
            return started[-1]

        def slow_look(folder, left, entry, entries, meanwhile=None):
            looks.append(time.monotonic())
            time.sleep(0.2)
            if len(looks) == 3:
                raise OverBudget('the third look finds too much')
            return 0, False

        def stopped(why, **how):
            try:
                real['un7z']('a.7z', watched, 1_000, 1_000, 5, first=0.05, most=0.1, **how)
            except OverBudget as e:
                assert why in str(e), e
                assert started[-1].poll() is not None, 'the stand-in for 7z was left running'
                return
            raise AssertionError(f'{why}: 7z was not stopped')
        watched, looks, look = os.path.join(root, 'watched', 'a.part'), [], on_disk
        os.makedirs(watched)
        subprocess.Popen = never_ends
        globals().update(on_disk=slow_look)
        try:
            stopped('the third look')
            assert len(looks) == 3 and max(b - a for a, b in zip(looks, looks[1:])) < 2, [b - a for a, b in zip(looks, looks[1:])]
            assert LOOK_EVERY <= 10  # and that ceiling is seconds, as the tool runs
            # Between two looks the disk's free space is read, which needs no walk through the folder: fallen by
            # more than the pack may take and the margin since 7z started (here 1,000 and 1,000), 7z is stopped
            # there and then. No look is needed for it (the folder is not even there), and a smaller fall, as other
            # programs cause, does not stop it.
            os.rmdir(watched)
            del looks[:]
            space = [10_000, 9_500, 10_400, 8_000, 7_999]
            reads = []
            stopped('the disk filled up', margin=1_000, free=lambda folder: reads.append(folder) or space[len(reads) - 1])
            assert reads == [os.path.dirname(watched)] * len(space) and not looks, (reads, looks)
            # a disk that does not tell its free space: the looks alone stop it, as before
            os.makedirs(watched)
            stopped('the third look', margin=0, free=lambda folder: None)
            # The free space is read during a look as well. Here the real look walks a folder that takes half a
            # second a file to read, and the free space falls as the walk begins: 7z is stopped from inside the walk,
            # a second into it. Read only between the looks, the fall was not seen before the walk had come to its end.
            globals().update(on_disk=look)
            for i in range(5):
                open(os.path.join(watched, f'{i}.bin'), 'wb').close()
            walked, scandir = [], os.scandir

            class slow_scandir:
                def __init__(self, folder):
                    self.found = scandir(folder)

                def __enter__(self):
                    return self

                def __exit__(self, *a):
                    self.found.close()

                def __iter__(self):
                    for e in self.found:
                        walked.append(e.name)
                        time.sleep(0.5)
                        yield e
            os.scandir = slow_scandir
            try:
                stopped('the disk filled up', margin=1_000, free=lambda folder: 0 if walked else 10_000)
            finally:
                os.scandir = scandir
            assert 2 <= len(walked) < 5, walked  # two files take the first second; the walk did not get to the fifth
        finally:
            subprocess.Popen = popen
            globals().update(on_disk=look)
        # the walk calls back once a second at the most, and a quick one not at all
        ticks = []
        assert on_disk(watched, 1_000, 1_000, 50, lambda: ticks.append(1)) == (0, False) and not ticks
        assert free_bytes(os.path.join(root, 'no-such-folder')) is None and free_bytes(root) > 0
        assert all(p.poll() is not None for p in started), 'a program was left running'
        # index.json: a write that stops half-way leaves the old one as it was
        index = os.path.join(root, 'index.json')
        write_json(index, {'assets': [1]})
        try:
            write_json(index, {'assets': list(range(1000)) + [object()]})
            raise AssertionError('this cannot be written')
        except TypeError:
            assert os.path.getsize(index + '.part') > 1_000  # it did stop half-way
        assert json.load(open(index)) == {'assets': [1]}
        # every ImageMagick call, the montage too, carries the limits and works in a folder of its own under the
        # given root (on disk), which is gone afterwards. ImageMagick itself is not needed for this
        tmp = os.path.join(root, 'work')
        os.makedirs(tmp)
        calls = []

        def magick(args, **k):
            env = k.get('env') or {}
            calls.append((args, env.get('MAGICK_TEMPORARY_PATH', ''), env.get('TMPDIR'), os.path.isdir(env.get('MAGICK_TEMPORARY_PATH', ''))))
            open(args[-1], 'wb').close()
            return subprocess.CompletedProcess(args, 0)
        subprocess.run = magick
        assert sheet('magick', ['x/a.png', 'x/b.jpg'], os.path.join(root, 'made.png'), 64, tmp)
        subprocess.run = real['run']
        assert len(calls) == 3 and calls[2][0][1] == 'montage', calls
        for args, work, other, there in calls:
            assert there and other == work and os.path.dirname(work) == tmp, (work, other, there)
            for kind, most in MAGICK_LIMITS:
                assert any(args[i:i + 3] == ['-limit', kind, most] for i in range(len(args))), (kind, args)
        assert {k for k, _ in MAGICK_LIMITS} >= {'memory', 'map', 'area', 'disk'}
        assert os.listdir(tmp) == [], os.listdir(tmp)
        # no work folder (a full or read-only home): the pictures' folder is indexed without a picture, with one
        # line in the log, and the system's temporary folder is not used instead
        said = io.StringIO()
        with contextlib.redirect_stdout(said):
            assert not sheet('magick', ['x/a.png'], os.path.join(root, 'none.png'), 64, os.path.join(root, 'no-such-folder'))
        assert 'work folder' in said.getvalue() and not os.path.exists(os.path.join(root, 'none.png')), said.getvalue()
        raw = os.path.join(root, 'pictures', 'raw')
        os.makedirs(os.path.join(raw, 'icons'))
        open(os.path.join(root, 'pictures', 'not-a-folder'), 'wb').close()
        calls, said = [], io.StringIO()
        shutil.which, subprocess.run = (lambda name: 'magick'), magick
        os.environ.update(HOME=os.path.join(root, 'pictures', 'not-a-folder'), USERPROFILE=os.path.join(root, 'pictures', 'not-a-folder'))
        try:
            with contextlib.redirect_stdout(said):
                got = sheets(raw, os.path.join(root, 'pictures', 'out'), [os.path.join(raw, 'icons', 'a.png')], [], 64)
        finally:
            shutil.which, subprocess.run = real['which'], real['run']
            for k, v in home.items():
                os.environ.pop(k) if v is None else os.environ.update({k: v})
        assert [a['path'] for a in got] == ['icons'] and 'thumb' not in got[0] and not calls, (got, calls)
        assert said.getvalue().count('\n') == 1 and 'work folder' in said.getvalue(), said.getvalue()
        # a contact sheet: a picture that needs more than the limits gets none, and no work file stays behind
        if shutil.which('magick'):
            def png(path, side):
                def chunk(kind, data):
                    return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
                rows = (b'\0' + bytes((side + 7) // 8)) * side
                open(path, 'wb').write(b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', side, side, 1, 0, 0, 0, 0))
                                       + chunk(b'IDAT', zlib.compress(rows)) + chunk(b'IEND', b''))
            png(os.path.join(root, 'small.png'), 64)
            png(os.path.join(root, 'huge.png'), 6000)
            tmp = os.path.join(root, 'tmp')
            os.makedirs(tmp)
            tight = (('memory', '1MiB'), ('map', '1MiB'), ('area', '1MP'), ('disk', '10MiB'))
            assert sheet(shutil.which('magick'), [os.path.join(root, 'small.png')], os.path.join(root, 'sheet.png'), 64, tmp, tight)
            assert not sheet(shutil.which('magick'), [os.path.join(root, 'huge.png')], os.path.join(root, 'none.png'), 64, tmp, tight)
            assert os.listdir(tmp) == [], os.listdir(tmp)
        else:
            skipped.append('ImageMagick is not installed: the contact sheet was not checked')
        # the work folder is on disk under the app's cache, and what a killed run left there a while ago goes
        tmp = scratch()
        assert os.path.dirname(tmp) == os.path.join(os.path.expanduser('~'), '.cache', 'asset-shelf')
        left, fresh = os.path.join(tmp, 'sheet-check-left'), os.path.join(tmp, 'sheet-check-fresh')
        try:
            os.makedirs(os.path.join(left, 'x'), exist_ok=True)
            os.makedirs(fresh, exist_ok=True)
            os.utime(left, (time.time() - 2 * 86400,) * 2)
            scratch()
            assert not os.path.exists(left) and os.path.exists(fresh)
        finally:
            shutil.rmtree(left, ignore_errors=True)
            shutil.rmtree(fresh, ignore_errors=True)
    finally:
        globals().update(write_zip=real['write_zip'], un7z=real['un7z'])
        subprocess.Popen, subprocess.run, shutil.which = real['Popen'], real['run'], real['which']
        for p in started:  # whatever a failed check left running must not go on writing
            if p.poll() is None:
                p.kill()
                p.wait()
        shutil.rmtree(root, ignore_errors=True)
    print('index_raw.py: ok' + ''.join(f' ({s})' for s in skipped))


if __name__ == '__main__':
    _check() if '--self-check' in sys.argv[1:] else main()
