#!/usr/bin/env python3
"""What the sync tools (fab_sync.py, kitbash_sync.py) share so that a download cannot hurt the library:

    swap_in(new, live)        the new copy of a pack takes the old one's place, and the old one is only deleted after
    unchecked(index, pack)    a pack whose files were replaced loses the safety verdict of the files it held before
                              (itch_sync.py uses this one too)
    write_json(path, obj)     a file is written whole or not at all (a .part file, then a rename)
    urlopen(request)          urllib's, except that a redirect to another host does not get the sign-in headers
    need_space([(folder, bytes), ...], what)     refuses a download that does not fit, with room to spare
    Budget, copy_capped       how much an archive may unpack to, and how much a download may bring
    download_each(...)        the packs one by one under the library's lock, with a report of the ones that failed,
                              also when the run has to stop in the middle

    sync_safe.py --self-check
"""
import contextlib
import json
import os
import shutil
import sys
import urllib.parse
import urllib.request

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # run with -I: the tools' own folder is not on the path
from library_lock import Busy, held

SPACE_MARGIN = 5 * 10 ** 9  # kept free after a download: a disk filled to the last byte breaks the next write of anything
SECRET_HEADERS = ('authorization', 'cookie', 'proxy-authorization')
ASIDE = '.swap-old'          # <folder>.swap-old: a pack's old copy while its new one moves in. Not a name anyone gives a backup


class Refused(RuntimeError):
    """Over a limit or out of room: trying again would not help."""


def gb(n):
    return f'{n / 1e9:.1f} GB'


# ---- files written whole ----

def write_whole(path, data):
    """Bytes to path through path.part and a rename: a reader, or a run that is cut off, never sees half a file."""
    part = path + '.part'
    try:
        with open(part, 'wb') as f:
            f.write(data)
            f.flush()
            os.fsync(f.fileno())
        os.replace(part, path)
    except BaseException:
        with contextlib.suppress(OSError):
            os.remove(part)
        raise


def write_json(path, obj):
    write_whole(path, json.dumps(obj, indent=1).encode())


# ---- sign-in headers stay with their host ----

def origin(url):
    u = urllib.parse.urlsplit(url)
    return u.scheme, (u.hostname or '').lower(), u.port or {'https': 443, 'http': 80}.get(u.scheme)


class KeepSecrets(urllib.request.HTTPRedirectHandler):
    """urllib sends every header of a request on to wherever a redirect points. The headers that sign you in go no
    further than the host (and scheme and port) they were meant for."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        new = super().redirect_request(req, fp, code, msg, headers, newurl)
        if new is not None and origin(new.full_url) != origin(req.full_url):
            for store in (new.headers, new.unredirected_hdrs):
                for k in [k for k in store if k.lower() in SECRET_HEADERS]:
                    del store[k]
        return new


_opener = urllib.request.build_opener(KeepSecrets)


def urlopen(req, timeout=60):
    return _opener.open(req, timeout=timeout)


# ---- room on the disk ----

def free(folder):
    """Bytes free on the folder's disk; None when the disk does not say how large it is (some network mounts)."""
    u = shutil.disk_usage(folder)
    return u.free if u.total else None


def device(folder):
    return os.stat(folder).st_dev


def need_space(wants, what):
    """wants: (folder, bytes about to be written there) pairs; folders on one disk are counted together. Raises
    Refused when a disk would be left with less than SPACE_MARGIN; a disk that does not tell is not judged."""
    disks = {}
    for folder, size in wants:
        d = disks.setdefault(device(folder), [folder, 0])
        d[1] += size
    for folder, size in disks.values():
        have = free(folder)
        if have is not None and have < size + SPACE_MARGIN:
            raise Refused(f'not enough space for {what}: it needs {gb(size)} and {gb(SPACE_MARGIN)} to spare, '
                          f'{folder} has {gb(have)} free')


# ---- limits ----

def copy_capped(src, dst, limit, over, seen=None):
    """src to dst a megabyte at a time; Refused(over) as soon as more than limit bytes have come. seen(block) gets
    every block written (a running hash). -> bytes copied"""
    n = 0
    for block in iter(lambda: src.read(1 << 20), b''):
        n += len(block)
        if n > limit:
            raise Refused(over)
        dst.write(block)
        if seen:
            seen(block)
    return n


class Budget:
    """What one pack's archives may unpack to: bytes in all, bytes in one file, number of files. Counted on what
    really comes out as well as on what the archive says of itself."""

    def __init__(self, total, entry, entries):
        self.total, self.entry, self.entries, self.used, self.count = total, entry, entries, 0, 0

    def declared(self, name, sizes):
        """Before anything is written: the sizes an archive states for the files about to be unpacked."""
        if self.count + len(sizes) > self.entries:
            raise Refused(f'{name}: more than {self.entries} files')
        if sizes and max(sizes) > self.entry:
            raise Refused(f'{name}: a file in it unpacks to more than {gb(self.entry)}')
        if self.used + sum(sizes) > self.total:
            raise Refused(f'{name}: unpacks to more than {gb(self.total)} in all')

    def copy(self, src, dst, name):
        self.count += 1
        if self.count > self.entries:
            raise Refused(f'{name}: more than {self.entries} files')
        left = self.total - self.used
        limit, over = ((self.entry, f'{name}: a file in it unpacks to more than {gb(self.entry)}') if self.entry <= left
                       else (left, f'{name}: unpacks to more than {gb(self.total)} in all'))
        try:
            n = copy_capped(src, dst, limit, over)
        except Refused:
            self.used = self.total  # nothing more comes out of this pack's archives
            raise
        self.used += n
        return n


# ---- the new copy in, the old one out ----

def recover(live, aside=None):
    """Puts right what a run that was cut off inside swap_in left behind: the old copy that was set aside goes back
    when nothing took its place, and is deleted when the new copy did."""
    aside = aside or live + ASIDE
    if os.path.lexists(aside):
        if os.path.lexists(live):
            shutil.rmtree(aside)
        else:
            os.rename(aside, live)


def unchecked(index, pack):
    """Takes away what the safety scan said about the pack folder pack (<index>/<pack>/safety.json): its files were
    just replaced, and a verdict on the old ones says nothing about the new. Until a scan has seen them (an index
    run, Check this pack) the pack reads as not checked, in the app and to shelf pull. The app does the same for the
    syncs it runs; done here, it also holds for a sync run by hand with no index run behind it. Without an index
    folder there is nothing to do. A verdict that is there and cannot be deleted fails the download: the pack must
    not go on as up to date under it."""
    if not index:
        return
    try:
        os.remove(os.path.join(index, pack, 'safety.json'))
    except FileNotFoundError:
        pass
    except OSError as e:
        raise RuntimeError(f'the new files are in, but the safety verdict of the earlier ones could not be taken away ({e}): scan the pack again before you use it')


def swap_in(fresh, live, aside=None, log=print, then=None):
    """fresh (complete and checked) becomes live. The old live folder is moved aside first, fresh is moved in, and
    only then is the old one deleted, so whichever step fails there is a whole pack at live: the old one when the
    new one could not be moved in, the new one when the old one could not be deleted. then() runs as soon as the new
    copy is in, before the old one is deleted (which can take long): what has to follow the new files at once."""
    aside = aside or live + ASIDE
    recover(live, aside)
    had = os.path.lexists(live)
    if had:
        os.rename(live, aside)  # fails: nothing has changed
    try:
        os.rename(fresh, live)
    except BaseException:
        if had:
            try:
                os.rename(aside, live)
            except OSError as e:  # recover() does it at the next download of this pack
                log(f'  the old copy could not be put back ({e}); it is kept as {aside}')
        raise
    if then:
        then()
    if had:
        try:
            shutil.rmtree(aside)
        except OSError as e:  # the new copy is in place: not a failed download. recover() deletes the rest later
            log(f'  the old copy could not be deleted yet ({e}): {aside}')


# ---- one pack after the other ----

def download_each(rows, packs, what, one, log, before=None):
    """one(row) for every plan row, holding the library's lock (library_lock.py) for the whole run: when another
    writer has it, says so and exits with code 3. A row that fails is logged and goes into the report, and the others
    still run. before() runs first, under the same lock.
    When one(row) ends the whole run (the tools do so with sys.exit when the sign-in is refused; Ctrl+C), the loop
    stops there and that row and the ones after it go into the report: the caller still writes what arrived, so that
    it gets indexed, before it raises what is returned as the third value.
    -> (the pack folders that arrived, [{"title", "slug", "error"}] for the ones that did not,
        None or the SystemExit or KeyboardInterrupt that stopped the run)"""
    changed, failed, stop = [], [], None
    try:
        with held(packs, what):
            if before:
                before()
            for n, row in enumerate(rows):
                log(f"DOWNLOAD {row['title']}")
                try:
                    one(row)
                    changed.append(row['slug'])
                except Exception as e:  # one pack failing does not stop the others
                    log(f"FAIL {row['title']}: {e}")
                    failed.append({'title': row['title'], 'slug': row['slug'], 'error': str(e) or type(e).__name__})
                except (SystemExit, KeyboardInterrupt) as e:
                    stop = e
                    why = e.code if isinstance(e, SystemExit) and isinstance(e.code, str) and e.code else 'the run was stopped'
                    log(f"FAIL {row['title']}: {why}")
                    failed.append({'title': row['title'], 'slug': row['slug'], 'error': why})
                    failed += [{'title': r['title'], 'slug': r['slug'], 'error': f'not tried: {why}'} for r in rows[n + 1:]]
                    break
    except Busy as e:
        print(e, flush=True)
        sys.exit(3)
    return changed, failed, stop


@contextlib.contextmanager
def scratch(name):
    """A folder for a self-check's made-up library: on disk, not in /tmp (memory on many desktops), unless TMPDIR
    says where."""
    import tempfile
    base = os.environ.get('TMPDIR') or os.path.expanduser('~/.cache/asset-shelf/scratch')
    os.makedirs(base, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix=name + '-', dir=base) as d:
        yield d


@contextlib.contextmanager
def patched(obj, **names):
    """For the self-checks: obj's attributes replaced for the length of the block."""
    old = {k: getattr(obj, k) for k in names}
    for k, v in names.items():
        setattr(obj, k, v)
    try:
        yield
    finally:
        for k, v in old.items():
            setattr(obj, k, v)


def failing(step):
    """For the self-checks: patches that make one step of swap_in fail ('aside', 'in', 'back' = 'in' and the way
    back, 'delete'), as a disk or a share that drops out would."""
    rename, rmtree = os.rename, shutil.rmtree

    def bad_rename(a, b, *more, **kw):
        if (step == 'aside' and str(b).endswith(ASIDE)) or (step in ('in', 'back') and str(a).endswith('.new')) \
                or (step == 'back' and str(a).endswith(ASIDE)):
            raise OSError(f'made-up failure: {step}')
        return rename(a, b, *more, **kw)

    def bad_rmtree(p, *more, **kw):
        if step == 'delete' and str(p).endswith(ASIDE):
            raise OSError('made-up failure: delete')
        return rmtree(p, *more, **kw)
    stack = contextlib.ExitStack()
    stack.enter_context(patched(os, rename=bad_rename))
    stack.enter_context(patched(shutil, rmtree=bad_rmtree))
    return stack


def failing_write(name):
    """For the self-checks: a patch that makes the last step of writing a file of that name fail (the rename of its
    .part file), as a share that drops out would. A file that is not written through write_whole does not notice,
    which is what the checks catch."""
    replace = os.replace

    def bad_replace(a, b, *more, **kw):
        if os.path.basename(b) == name:
            raise OSError(f'made-up failure: writing {name}')
        return replace(a, b, *more, **kw)
    return patched(os, replace=bad_replace)


def _redirects_for_real():
    """Two servers on this computer: one redirects to the other, which answers with the headers it was sent."""
    import http.server
    import threading

    class H(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path.startswith('/to/'):
                self.send_response(302)
                self.send_header('Location', f'http://127.0.0.1:{self.path[4:]}/seen')
                self.send_header('Content-Length', '0')
                self.end_headers()
                return
            body = json.dumps({k.lower(): v for k, v in self.headers.items()}).encode()
            self.send_response(200)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *a):
            pass
    try:
        a, b = (http.server.HTTPServer(('127.0.0.1', 0), H) for _ in range(2))
    except OSError as e:
        print(f'sync_safe.py: the redirect check against local servers is skipped ({e})')
        return
    threads = [threading.Thread(target=s.serve_forever, daemon=True) for s in (a, b)]
    try:
        for t in threads:
            t.start()
        pa, pb = a.server_address[1], b.server_address[1]
        ours = urllib.request.build_opener(KeepSecrets, urllib.request.ProxyHandler({}))

        def seen(to):
            req = urllib.request.Request(f'http://127.0.0.1:{pa}/to/{to}', headers={'Cookie': 'accessToken=x', 'Authorization': 'bearer x', 'User-Agent': 'check'})
            return json.load(ours.open(req, timeout=10))
        other, same = seen(pb), seen(pa)
        assert 'cookie' not in other and 'authorization' not in other and other['user-agent'] == 'check', other
        assert same.get('cookie') == 'accessToken=x' and same.get('authorization') == 'bearer x', same
    finally:
        for s in (a, b):
            s.shutdown()
            s.server_close()


def _check():
    import io
    import types
    quiet = lambda *_: None
    # the redirect rule
    h = KeepSecrets()
    req = urllib.request.Request('https://site.example/a', headers={'Cookie': 'c=1', 'Authorization': 'bearer t', 'User-Agent': 'ua'})
    req.add_unredirected_header('Authorization', 'bearer t')

    def after(url):
        new = h.redirect_request(req, None, 302, 'Found', {}, url)
        return {k.lower() for k in list(new.headers) + list(new.unredirected_hdrs)}
    assert after('https://site.example/b') >= {'cookie', 'authorization', 'user-agent'}
    assert after('https://site.example:443/b') >= {'cookie', 'authorization'}
    for elsewhere in ('https://other.example/b', 'https://sub.site.example/b', 'http://site.example/b', 'https://site.example:8443/b'):
        assert after(elsewhere) == {'user-agent'}, elsewhere
    kinds = [type(x) for x in _opener.handlers if isinstance(x, urllib.request.HTTPRedirectHandler)]
    assert kinds == [KeepSecrets], kinds  # urlopen() here has no other redirect handler
    _redirects_for_real()

    with scratch('sync-safe-check') as d:
        # written whole
        p = os.path.join(d, 'pack.json')
        write_json(p, {'build': 1})
        try:
            write_json(p, {'build': object()})  # cannot be written
            raise AssertionError('must fail')
        except TypeError:
            pass
        def no_replace(*a):
            raise OSError('made-up failure')
        with patched(os, replace=no_replace):
            try:
                write_json(p, {'build': 2})
                raise AssertionError('must fail')
            except OSError:
                pass
        assert json.load(open(p)) == {'build': 1} and os.listdir(d) == ['pack.json']

        # the swap, with a failure at each step
        live, fresh = os.path.join(d, 'unreal'), os.path.join(d, 'unreal.new')

        def make(folder, text):
            os.makedirs(folder)
            open(os.path.join(folder, 'a.uasset'), 'w').write(text)

        def now():
            return open(os.path.join(live, 'a.uasset')).read()
        make(fresh, 'one')
        swap_in(fresh, live, log=quiet)  # nothing there before
        assert now() == 'one' and sorted(os.listdir(d)) == ['pack.json', 'unreal']
        for step in ('aside', 'in', 'back'):
            make(fresh, 'two')
            with failing(step):
                try:
                    swap_in(fresh, live, log=quiet)
                    raise AssertionError(f'{step}: must fail')
                except OSError:
                    pass
            if step == 'back':  # as after a run that was killed between the two moves: no pack until recover()
                assert not os.path.exists(live) and os.path.isdir(live + ASIDE)
                recover(live)
            assert now() == 'one' and not os.path.exists(live + ASIDE), step
            shutil.rmtree(fresh)
        make(fresh, 'two')
        with failing('delete'):
            swap_in(fresh, live, log=quiet)  # the new copy is in: not an error
        assert now() == 'two' and os.path.isdir(live + ASIDE)
        make(fresh, 'three')
        swap_in(fresh, live, log=quiet)  # the leftover goes first
        assert now() == 'three' and sorted(os.listdir(d)) == ['pack.json', 'unreal']

        # what has to follow the new files runs when they are in and the old ones are still to be deleted, and not
        # when the swap failed; a replaced pack's safety verdict goes that way, and no other pack's
        seen = []
        for step in ('aside', 'in', 'back'):
            make(fresh, 'four')
            with failing(step):
                try:
                    swap_in(fresh, live, log=quiet, then=lambda: seen.append(step))
                    raise AssertionError(f'{step}: must fail')
                except OSError:
                    pass
            recover(live)
            shutil.rmtree(fresh)
        assert seen == [] and now() == 'three'
        index = os.path.join(d, 'index')
        verdicts = [os.path.join(index, n, 'safety.json') for n in ('a_pack', 'another')]
        for v in verdicts:
            os.makedirs(os.path.dirname(v))
            open(v, 'w').write('{"level": "ok", "complete": true, "findings": []}')
        make(fresh, 'four')
        swap_in(fresh, live, log=quiet, then=lambda: (seen.append((now(), os.path.isdir(live + ASIDE))), unchecked(index, 'a_pack')))
        assert seen == [('four', True)] and [os.path.exists(v) for v in verdicts] == [False, True], seen
        unchecked(index, 'a_pack')    # none there: nothing to do
        unchecked(index, 'never_indexed')
        unchecked(None, 'another')    # no index folder given
        assert os.path.exists(verdicts[1]) and sorted(os.listdir(index)) == ['a_pack', 'another']
        os.remove(verdicts[1])
        os.mkdir(verdicts[1])         # (a stand-in for a verdict that cannot be deleted)
        try:
            unchecked(index, 'another')
            raise AssertionError('a verdict that cannot be taken away must fail the download')
        except RuntimeError as e:
            assert 'could not be taken away' in str(e)
        make(fresh, 'five')
        with failing('delete'):
            swap_in(fresh, live, log=quiet, then=lambda: seen.append(now()))  # the old copy stays for now: still told
        assert seen[-1] == 'five'
        recover(live)  # (clears away the old copy the made-up failure left)
        assert not os.path.exists(live + ASIDE)

        # room on the disk
        with patched(sys.modules[__name__], free=lambda folder: SPACE_MARGIN + 100):
            need_space([(d, 100)], 'a pack')
            need_space([(d, 60), (d, 40)], 'a pack')
            for wants in ([(d, 101)], [(d, 60), (d, 41)]):  # one disk: the two folders are counted together
                try:
                    need_space(wants, 'a pack')
                    raise AssertionError('must not fit')
                except Refused as e:
                    assert 'not enough space for a pack' in str(e)
            with patched(sys.modules[__name__], device=lambda folder: folder):
                need_space([(d, 60), (live, 41)], 'a pack')  # two disks: each has room
        with patched(shutil, disk_usage=lambda folder: types.SimpleNamespace(total=0, used=0, free=0)):
            need_space([(d, 10 ** 15)], 'a pack')  # a mount that reports no size at all is not taken for a full disk

        # limits
        out = io.BytesIO()
        assert copy_capped(io.BytesIO(b'x' * 10), out, 10, 'too big') == 10 and out.getvalue() == b'x' * 10
        try:
            copy_capped(io.BytesIO(b'x' * 11), io.BytesIO(), 10, 'too big')
            raise AssertionError('must stop')
        except Refused as e:
            assert str(e) == 'too big'
        b = Budget(total=25, entry=10, entries=3)
        b.declared('kit.zip', [10, 10, 5])
        for sizes, word in (([11], 'a file in it'), ([10, 10, 6], 'in all'), ([1, 1, 1, 1], 'more than 3 files')):
            try:
                b.declared('kit.zip', sizes)
                raise AssertionError('must refuse')
            except Refused as e:
                assert word in str(e), e
        assert b.copy(io.BytesIO(b'x' * 10), io.BytesIO(), 'kit.zip') == 10
        try:
            b.copy(io.BytesIO(b'x' * 11), io.BytesIO(), 'kit.zip')  # whatever the archive said of it
            raise AssertionError('must refuse')
        except Refused as e:
            assert 'a file in it' in str(e)
        b = Budget(total=25, entry=10, entries=3)
        for n in (10, 10):
            b.copy(io.BytesIO(b'x' * n), io.BytesIO(), 'kit.zip')
        try:
            b.copy(io.BytesIO(b'x' * 6), io.BytesIO(), 'kit.zip')
            raise AssertionError('must refuse')
        except Refused as e:
            assert 'in all' in str(e)
        b = Budget(total=25, entry=10, entries=1)
        b.copy(io.BytesIO(b'x'), io.BytesIO(), 'kit.zip')
        try:
            b.copy(io.BytesIO(b'x'), io.BytesIO(), 'kit.zip')
            raise AssertionError('must refuse')
        except Refused as e:
            assert 'more than 1 files' in str(e)

        # one pack after the other: the report, and the lock
        packs = os.path.join(d, 'packs')
        os.makedirs(packs)
        rows = [{'title': 'A', 'slug': 'a_1'}, {'title': 'B', 'slug': 'b_2'}, {'title': 'C', 'slug': 'c_3'}]

        def one(row):
            assert os.path.exists(os.path.join(packs, '.shelf-lock'))
            if row['slug'] == 'b_2':
                raise RuntimeError('no luck')
        changed, failed, stop = download_each(rows, packs, 'check', one, quiet)
        assert changed == ['a_1', 'c_3'] and failed == [{'title': 'B', 'slug': 'b_2', 'error': 'no luck'}] and stop is None
        assert not os.path.exists(os.path.join(packs, '.shelf-lock'))
        # a pack ends the whole run (the sign-in is refused): what arrived before it is still returned, the rest is
        # in the report, and the caller gets the exit to raise once it has written both down
        for ending, why in ((SystemExit('the sign-in was refused'), 'the sign-in was refused'), (SystemExit(2), 'the run was stopped'),
                            (KeyboardInterrupt(), 'the run was stopped')):
            tried = []

            def one(row):
                tried.append(row['slug'])
                if row['slug'] == 'b_2':
                    raise ending
            changed, failed, stop = download_each(rows, packs, 'check', one, quiet)
            assert changed == ['a_1'] and tried == ['a_1', 'b_2'] and stop is ending, (changed, tried, stop)
            assert failed == [{'title': 'B', 'slug': 'b_2', 'error': why}, {'title': 'C', 'slug': 'c_3', 'error': 'not tried: ' + why}], failed
            assert not os.path.exists(os.path.join(packs, '.shelf-lock'))
        other_writer(packs)
        with contextlib.redirect_stdout(io.StringIO()) as said:
            try:
                download_each(rows, packs, 'check', lambda row: None, quiet)
                raise AssertionError('two writers')
            except SystemExit as e:
                assert e.code == 3 and 'the library is in use' in said.getvalue()
    print('sync_safe.py: ok')


def other_writer(packs):
    """For the self-checks: a lock as another computer's run would hold it."""
    import time
    with open(os.path.join(packs, '.shelf-lock'), 'w') as f:
        json.dump({'host': 'another-computer', 'pid': 1, 'what': 'index', 'since': time.time()}, f)


if __name__ == '__main__':
    _check()
