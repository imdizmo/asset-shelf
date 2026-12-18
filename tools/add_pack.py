#!/usr/bin/env python3
"""Adds your own folder or archive of models to the library, as a pack of loose files.

    add_pack.py --packs <packs dir> --index <index dir> [--changed <out.txt>] <folder or archive>...
    add_pack.py --packs <packs dir> --index <index dir> [--changed <out.txt>] --inbox
    add_pack.py --self-check

Each folder or archive (.zip, .7z, .rar) becomes one pack, laid out the way itch_sync.py lays out a download:
<packs>/added_<name>/raw/<format>/<name>/... for a folder (the format is the best model format found in it: fbx, else
blender, gltf, obj, else other), <packs>/added_<name>/raw/<format>/<name>.zip for an archive, which stays an archive
and keeps its ending: the indexer unpacks it, with its limits. <index>/added_<name>/pack.json gets the title (the
folder or file name), acquired = now and source "added by hand". The pack folders added go to --changed, one a line,
for index_library.py --kind raw --redo <file> --order <file>.

Nothing is ever written over: a name that is taken (a pack, an index, a pack on the removed list) gets _2, _3…
Links in the source are not followed and not copied, nor are special files. A source with a folder or file that cannot
be read is not added at all. A source that is inside the library, or holds it, is refused. The run holds the library
lock (library_lock.py); when another writer has it, exit code 3.

--inbox: every folder or archive in <library>/inbox/ (beside the packs folder) is added the same way, then moved to
inbox/added/. Put a folder there whole: one that is still being copied in is added as far as it got.

A run goes on to its end when nobody reads its progress any more (the app that started it was closed).
"""
import argparse, contextlib, json, os, re, shutil, stat, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # run with -I: the tools' own folder is not on the path
import library_lock
from removed import removed

ARCHIVES = ('.zip', '.7z', '.rar')
RANK = ['fbx', 'blender', 'gltf', 'obj', 'other']
BY_EXT = {'.fbx': 'fbx', '.blend': 'blender', '.glb': 'gltf', '.gltf': 'gltf', '.obj': 'obj'}


def log(*a):
    """A line of progress. When its reader is gone (the app was closed while packs were being copied) the run goes
    on without one: stopped at this line, a pack that is whole would stay in the inbox and be added a second time."""
    try:
        print(time.strftime('%H:%M:%S'), *a, flush=True)
    except OSError:
        # what is said from here on goes nowhere; left pointing at the closed reader, the lines Python still holds
        # would fail the run once more as it ends
        with contextlib.suppress(OSError, ValueError):
            nowhere = os.open(os.devnull, os.O_WRONLY)
            os.dup2(nowhere, sys.stdout.fileno())
            os.close(nowhere)


def slug(s):
    return re.sub(r'[^A-Za-z0-9._ -]+', '', s).strip().replace(' ', '_')[:90] or 'x'


def leaf(base, is_dir):
    """The name under raw/<format>/. An archive keeps its ending whatever else the name loses (letters that are not
    Latin, anything past 90 characters): the indexer and the safety scan know an archive by it, and one they do not
    know is neither unpacked nor looked into."""
    if is_dir:
        return slug(base)
    ext = next(e for e in ARCHIVES if base.lower().endswith(e))
    return (slug(base[:-len(ext)])[:90 - len(ext)].strip('.') or 'x') + ext


def short(s):
    return re.sub(r'[^A-Za-z0-9]+', '_', re.sub(r'[\(\[].*?[\)\]]', '', s)).strip('_')[:50]


def is_link(p):
    return os.path.islink(p) or getattr(os.path, 'isjunction', lambda _: False)(p)


def inside(a, b):
    """True when a is b or somewhere under it."""
    a, b = os.path.realpath(a), os.path.realpath(b)
    return a == b or a.startswith(b.rstrip(os.sep) + os.sep)


def stop(e):
    """For os.walk, which otherwise passes over a folder it cannot list: a pack with a part missing must not be
    reported as added."""
    raise e


def fmt_of(src, is_dir):
    """The raw/<format> folder: for a folder the best model format among its files, for an archive what its name says
    (as itch_sync.py judges a download), else 'other'."""
    if not is_dir:
        n = os.path.basename(src).lower()
        return next((f for k, f in (('fbx', 'fbx'), ('blend', 'blender'), ('gltf', 'gltf'), ('glb', 'gltf'), ('obj', 'obj')) if k in n), 'other')
    best = len(RANK) - 1
    for _, dirs, files in os.walk(src, onerror=stop):  # a linked folder is listed but never entered; stop: fail before copying
        for f in files:
            best = min(best, RANK.index(BY_EXT.get(os.path.splitext(f)[1].lower(), 'other')))
        if best == 0:
            break
    return RANK[best]


def copy_file(src, dest):
    """One ordinary file, streamed. A link is refused at the moment it is opened, not only when it was listed."""
    fd = os.open(src, os.O_RDONLY | getattr(os, 'O_NOFOLLOW', 0) | getattr(os, 'O_BINARY', 0))
    with os.fdopen(fd, 'rb') as f:
        st = os.fstat(f.fileno())
        if not stat.S_ISREG(st.st_mode):
            raise OSError(f'not an ordinary file: {src}')
        with open(dest, 'wb') as g:
            shutil.copyfileobj(f, g, 1 << 20)
    os.utime(dest, (st.st_atime, st.st_mtime))  # when a model was made is worth keeping


def copy_tree(src, dest):
    """The folder's ordinary files and folders. Links (to files or to folders) and special files stay behind: a link
    could bring in anything on the computer. Returns (files copied, entries left out)."""
    copied = left = 0
    for d, dirs, files in os.walk(src, onerror=stop):
        out = os.path.normpath(os.path.join(dest, os.path.relpath(d, src)))
        os.makedirs(out, exist_ok=True)
        for n in [n for n in dirs if is_link(os.path.join(d, n))]:
            dirs.remove(n)
            left += 1
        for n in files:
            p = os.path.join(d, n)
            if is_link(p) or not stat.S_ISREG(os.lstat(p).st_mode):
                left += 1
                continue
            copy_file(p, os.path.join(out, n))
            copied += 1
    return copied, left


def claim(packs, index, want, gone):
    """Makes and returns a pack folder nobody has: not among the packs, not in the index, and not on the removed list
    (a pack there by that name would look like a removal that did not finish). Making the folder fails when it is
    there already, so two runs never get the same one."""
    for i in range(1, 1000):
        name = want if i == 1 else f'{want}_{i}'
        if name in gone or os.path.lexists(os.path.join(index, name)):
            continue
        try:
            os.mkdir(os.path.join(packs, name))
            return name
        except FileExistsError:
            continue
    raise ValueError('no free pack folder name')


def add_one(src, packs, index, gone=()):
    """Copies one folder or archive in as a new pack (gone: the pack folders on the removed list). Returns (pack folder, title, files copied, entries left out);
    raises ValueError when it is not something to add. A copy that fails leaves nothing of the pack behind."""
    src = os.path.abspath(src)
    is_dir = os.path.isdir(src)
    if not is_dir and not (os.path.isfile(src) and src.lower().endswith(ARCHIVES)):
        raise ValueError('not a folder or an archive (.zip, .7z, .rar)')
    if any(inside(src, lib) or inside(lib, src) for lib in (packs, index)):
        raise ValueError('it is inside the library, or the library is inside it')
    base = os.path.basename(src)
    title = base if is_dir else os.path.splitext(base)[0]
    name = claim(packs, index, 'added_' + (short(title) or 'pack'), gone)
    pack, out, made_index = os.path.join(packs, name), os.path.join(index, name), False
    try:
        # under raw.part until it is whole: index_library.py only takes a pack that has raw/
        dest = os.path.join(pack, 'raw.part', fmt_of(src, is_dir), leaf(base, is_dir))
        if is_dir:
            copied, left = copy_tree(src, dest)
        else:
            os.makedirs(os.path.dirname(dest))
            copy_file(os.path.realpath(src), dest)  # the archive itself may be a link: it is the one that was named
            copied, left = 1, 0
        if not copied:
            raise ValueError('no file in it to copy')
        os.rename(os.path.join(pack, 'raw.part'), os.path.join(pack, 'raw'))
        os.makedirs(index, exist_ok=True)
        os.mkdir(out)
        made_index = True
        with open(os.path.join(out, 'pack.json'), 'w', encoding='utf-8') as f:
            json.dump({'title': title, 'seller': '', 'category': '', 'tags': [], 'licence': '', 'url': '',
                       'acquired': time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime()), 'description': '', 'cover': None,
                       'gallery': [], 'source': 'added by hand'}, f, indent=1)
    except BaseException:
        shutil.rmtree(pack, ignore_errors=True)  # ours alone: claim() made it
        if made_index:
            shutil.rmtree(out, ignore_errors=True)
        raise
    return name, title, copied, left


def inbox_of(packs):
    return os.path.join(os.path.dirname(os.path.abspath(packs)), 'inbox')


def free_name(folder, name):
    """name, or 'stem (2).ext'… when the folder has one already."""
    stem, ext = os.path.splitext(name)
    return next(n for n in (name if i == 1 else f'{stem} ({i}){ext}' for i in range(1, 10000)) if not os.path.lexists(os.path.join(folder, n)))


def run(o):
    """The run under the lock. Returns (pack folders added, how many failed)."""
    added, failed = [], 0
    sources, done = list(o.sources), None
    gone = set(removed(o.packs))  # a list that cannot be read stops the run: nothing is added on a guess
    if o.inbox:
        box = inbox_of(o.packs)
        done = os.path.join(box, 'added')
        os.makedirs(done, exist_ok=True)  # before anything is copied: what cannot be moved away would be added twice
        for n in sorted(os.listdir(box)):
            p = os.path.join(box, n)
            if n == 'added' or n.startswith('.'):
                continue
            if is_link(p) or not (os.path.isdir(p) or n.lower().endswith(ARCHIVES)):
                log(f'left alone (not a folder or an archive): {n}')
                continue
            sources.append(p)
        if not sources:
            log(f'the inbox is empty: put folders or archives into {box}')
    for src in sources:
        shown = os.path.basename(os.path.abspath(src))
        try:
            log(f'ADD {shown}')
            name, title, copied, left = add_one(src, o.packs, o.index, gone)
        except (ValueError, OSError) as e:  # one that fails does not stop the others
            log(f'FAIL {shown}: {e}')
            failed += 1
            continue
        added.append(name)
        log(f'  {title}: {copied} files as {name}' + (f', {left} links or special files left out' if left else ''))
        if done:
            try:
                os.rename(src, os.path.join(done, free_name(done, shown)))
            except OSError as e:
                log(f'FAIL {shown}: added, but it could not be moved to inbox/added ({e}): move it by hand, or it is added again')
                failed += 1
    return added, failed


def main(argv):
    if argv == ['--self-check']:
        return _check()
    a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    a.add_argument('--packs', required=True)
    a.add_argument('--index', required=True)
    a.add_argument('--changed', help='a text file that gets the pack folders added, one a line')
    a.add_argument('--inbox', action='store_true', help='add what is in <library>/inbox/, then move it to inbox/added/')
    a.add_argument('sources', nargs='*')
    o = a.parse_args(argv)
    if not o.sources and not o.inbox:
        a.error('a folder or an archive to add, or --inbox')
    if o.sources and o.inbox:
        a.error('--inbox takes no folder or archive: what it adds is moved to inbox/added, and a named one stays where it is')
    if not os.path.isdir(o.packs):
        print(f'no packs folder: {o.packs}')
        return 2
    try:
        with library_lock.held(o.packs, 'add a pack'):
            try:
                added, failed = run(o)
            except ValueError as e:
                print(f'{os.path.join(o.packs, "removed.json")} cannot be read: {e}')
                return 2
    except library_lock.Busy as e:
        print(e)
        return 3
    if o.changed:
        with open(o.changed, 'w', encoding='utf-8') as f:
            f.write(''.join(n + '\n' for n in added))
    log(f'ADD DONE {len(added)} added, {failed} failed')
    return 1 if failed else 0


def _check():
    import io, socket, subprocess, tempfile, zipfile
    quiet = contextlib.redirect_stdout(io.StringIO())
    with tempfile.TemporaryDirectory() as d:
        packs, index, src = os.path.join(d, 'lib', 'packs'), os.path.join(d, 'lib', 'index'), os.path.join(d, 'My Props (v2)')
        os.makedirs(packs)
        os.makedirs(os.path.join(src, 'models', 'textures'))
        os.makedirs(os.path.join(d, 'elsewhere'))
        for rel in ('models/crate.obj', 'models/crate.FBX', 'models/textures/wood.png', 'readme.txt'):
            open(os.path.join(src, rel), 'w').write(rel)
        open(os.path.join(d, 'elsewhere', 'secret.txt'), 'w').write('not yours')
        links = True
        try:
            os.symlink(os.path.join(d, 'elsewhere'), os.path.join(src, 'linked-folder'))
            os.symlink(os.path.join(d, 'elsewhere', 'secret.txt'), os.path.join(src, 'models', 'linked.txt'))
        except (OSError, NotImplementedError):
            links = False  # Windows without the right to make links
        args = ['--packs', packs, '--index', index, '--changed', os.path.join(d, 'changed.txt')]

        # layout: a folder goes under raw/<its best model format>/<its name>, with a pack.json in the index
        with quiet:
            assert main([*args, src]) == 0
        raw = os.path.join(packs, 'added_My_Props', 'raw')
        assert open(os.path.join(raw, 'fbx', 'My_Props_v2', 'models', 'textures', 'wood.png')).read() == 'models/textures/wood.png'
        assert not os.path.exists(os.path.join(packs, 'added_My_Props', 'raw.part'))
        meta = json.load(open(os.path.join(index, 'added_My_Props', 'pack.json')))
        assert meta['title'] == 'My Props (v2)' and meta['source'] == 'added by hand' and re.fullmatch(r'\d{4}-\d\d-\d\dT[\d:]{8}Z', meta['acquired']), meta
        assert open(os.path.join(d, 'changed.txt')).read() == 'added_My_Props\n'
        assert not os.path.exists(os.path.join(packs, library_lock.NAME)), 'the lock is given back'

        # links are not followed, and not copied either
        if links:
            got = {os.path.relpath(os.path.join(dd, f), raw) for dd, ds, fs in os.walk(raw) for f in fs + ds}
            assert not any('linked' in g or 'secret' in g for g in got), got

        # no overwrite: the same folder again is a second pack, and the first is as it was; a name on the removed list
        # or with only an index left is not taken either
        open(os.path.join(raw, 'fbx', 'My_Props_v2', 'readme.txt'), 'w').write('edited in the library')
        json.dump({'added_My_Props_2': {'title': 'gone on purpose'}}, open(os.path.join(packs, 'removed.json'), 'w'))
        os.makedirs(os.path.join(index, 'added_My_Props_3'))
        with quiet:
            assert main([*args, src]) == 0
        assert open(os.path.join(d, 'changed.txt')).read() == 'added_My_Props_4\n'
        assert open(os.path.join(raw, 'fbx', 'My_Props_v2', 'readme.txt')).read() == 'edited in the library'
        assert not os.path.exists(os.path.join(packs, 'added_My_Props_2')) and not os.path.exists(os.path.join(packs, 'added_My_Props_3'))

        # an archive stays an archive; what is neither, or is the library itself, is refused and leaves nothing behind
        with zipfile.ZipFile(os.path.join(d, 'Rocks.zip'), 'w') as z:
            z.writestr('rock.obj', 'o rock')
        before = set(os.listdir(packs))
        with quiet:
            assert main([*args, os.path.join(d, 'Rocks.zip'), os.path.join(src, 'readme.txt'), os.path.join(d, 'lib'), os.path.join(packs, 'added_My_Props')]) == 1
        assert set(os.listdir(packs)) - before == {'added_Rocks'}, os.listdir(packs)
        assert zipfile.ZipFile(os.path.join(packs, 'added_Rocks', 'raw', 'other', 'Rocks.zip')).namelist() == ['rock.obj']
        assert json.load(open(os.path.join(index, 'added_Rocks', 'pack.json')))['title'] == 'Rocks'

        # an archive keeps its ending when its name is too long or has no Latin letter: without it the indexer would not
        # unpack it and the safety scan would not look into it
        for n, want in (('L' * 97 + '.zip', 'L' * 86 + '.zip'), ('\u6728\u7bb1.ZIP', 'x.zip'), ('..7z', 'x.7z')):
            shutil.copy(os.path.join(d, 'Rocks.zip'), os.path.join(d, n))
            with quiet:
                assert main([*args, os.path.join(d, n)]) == 0
            pack = open(os.path.join(d, 'changed.txt')).read().strip()
            assert os.listdir(os.path.join(packs, pack, 'raw', 'other')) == [want], (n, os.listdir(os.path.join(packs, pack, 'raw', 'other')))
            assert os.path.splitext(want)[1] in ARCHIVES and len(want) <= 90

        # a folder that cannot be listed: the pack would lack a part, so it is not added and nothing of it stays
        # (the second time with the best format on top: looking for the format stops early there, and it is the copy
        # that meets the folder)
        for top, deep in (('a.obj', 'b.fbx'), ('a.fbx', 'b.obj')):
            part = os.path.join(d, 'Part ' + top)
            os.makedirs(os.path.join(part, 'locked'))
            for rel in (top, 'locked/' + deep):
                open(os.path.join(part, rel), 'w').write(rel)
            os.chmod(os.path.join(part, 'locked'), 0)
            try:
                os.listdir(os.path.join(part, 'locked'))
            except OSError:  # else an administrator, or a system without such rights: nothing to check
                before = set(os.listdir(packs)), set(os.listdir(index))
                with quiet:
                    assert main([*args, part]) == 1
                assert (set(os.listdir(packs)), set(os.listdir(index))) == before
            finally:
                os.chmod(os.path.join(part, 'locked'), 0o700)  # so the scratch folder can be deleted

        # --inbox with a named folder is refused: the named one would be moved to inbox/added with the rest
        try:
            with quiet, contextlib.redirect_stderr(io.StringIO()):
                main([*args, '--inbox', src])
            raise AssertionError('--inbox with a named folder ran')
        except SystemExit as e:
            assert e.code == 2
        assert os.path.isfile(os.path.join(src, 'readme.txt')) and not os.path.exists(os.path.join(d, 'lib', 'inbox'))

        # the inbox: added, then moved to inbox/added (never over what is there); other files stay where they are
        box = os.path.join(d, 'lib', 'inbox')
        for _ in range(2):
            os.makedirs(os.path.join(box, 'Barrels'))
            open(os.path.join(box, 'Barrels', 'barrel.gltf'), 'w').write('{}')
            open(os.path.join(box, 'notes.txt'), 'w').write('not a pack')
            with quiet:
                assert main([*args, '--inbox']) == 0
        assert sorted(os.listdir(box)) == ['added', 'notes.txt'] and sorted(os.listdir(os.path.join(box, 'added'))) == ['Barrels', 'Barrels (2)']
        assert os.path.exists(os.path.join(packs, 'added_Barrels', 'raw', 'gltf', 'Barrels', 'barrel.gltf')) and os.path.isdir(os.path.join(packs, 'added_Barrels_2'))
        with quiet:
            assert main([*args, '--inbox']) == 0  # empty: nothing to do is not a failure
        assert open(os.path.join(d, 'changed.txt')).read() == ''

        # nobody reads the progress (the app that started the run was closed: its end of the pipe is gone): the run
        # still adds every source, moves each out of the inbox, writes --changed and ends with 0. The tool is started
        # as a program of its own here: what matters is the real output and the exit code
        for n in ('Lamps', 'Chairs'):
            os.makedirs(os.path.join(box, n))
            open(os.path.join(box, n, n + '.obj'), 'w').write('o ' + n)
        r, w = os.pipe()
        os.close(r)
        try:
            ran = subprocess.run([sys.executable, '-I', os.path.abspath(__file__), *args, '--inbox'], stdout=w, stderr=subprocess.PIPE, text=True, timeout=300,
                                 env={k: v for k, v in os.environ.items() if k != 'SHELF_LOCK_PID'})
        finally:
            os.close(w)
        assert ran.returncode == 0 and not ran.stderr, (ran.returncode, ran.stderr)
        assert open(os.path.join(d, 'changed.txt')).read() == 'added_Chairs\nadded_Lamps\n'
        assert sorted(os.listdir(box)) == ['added', 'notes.txt'] and {'Chairs', 'Lamps'} <= set(os.listdir(os.path.join(box, 'added')))
        assert os.path.exists(os.path.join(packs, 'added_Lamps', 'raw', 'obj', 'Lamps', 'Lamps.obj')) and not os.path.exists(os.path.join(packs, library_lock.NAME))

        # a removed list that cannot be read stops the run
        os.rename(os.path.join(packs, 'removed.json'), os.path.join(d, 'removed.json'))
        open(os.path.join(packs, 'removed.json'), 'w').write('{broken')
        before = set(os.listdir(packs))
        with quiet:
            assert main([*args, src]) == 2
        assert set(os.listdir(packs)) == before
        os.replace(os.path.join(d, 'removed.json'), os.path.join(packs, 'removed.json'))

        # the lock: another writer holds the library, so nothing is added and the exit code is 3
        json.dump({'host': socket.gethostname(), 'pid': os.getpid(), 'what': 'sync', 'since': time.time()}, open(os.path.join(packs, library_lock.NAME), 'w'))
        before = set(os.listdir(packs))
        with quiet:
            assert main([*args, src]) == 3
        assert set(os.listdir(packs)) == before
    print('add_pack.py: ok')
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
