#!/usr/bin/env python3
"""Indexes every pack of a library that has no index yet, one at a time.

    index_library.py --packs <packs root> --index <index root> [--ready-file NAME] [--limit N]

A pack with unreal/Content is indexed in Unreal (index_pack.py); a pack with only raw/ files in Blender
(index_raw.py). A pack whose Unreal index fails with pictures is retried without them, so its assets still show.
--ready-file: only index packs whose folder holds that file (a downloader writes it last). Progress goes to stdout;
state is the index folder itself (a pack is done when <index>/<pack>/index.json exists), so it can be stopped and
started again at any time.

Each pack is looked through by safety_scan.py before an indexer opens it, and a raw pack once more after it:
index_raw.py unpacks the pack's archives, and the verdict has to cover what they held. So a raw pack's verdict
(<index>/<pack>/safety.json) is written by the scan after unpacking alone; what the scan before it found goes to the
pack's log, and a run that ends between the two leaves the pack without a verdict: not checked. With --unreal the
editor runs what a pack brings, so a pack the scan rates "danger", or could not look through completely, is not
indexed that way.
Pack folders on the library's removed list (removed.json) are left alone. The run holds the library's lock
(library_lock.py): when another job is writing to the library it says so and ends with exit code 3. Nothing an
indexer started is left running when the run goes on to the next pack or ends, also when it is stopped (SIGTERM,
Ctrl+C, or a hangup: its terminal closed, its ssh session dropped): the lock is only given back after that. Started
with nohup, the run goes on through a hangup, as nohup means it to.
"""
import argparse, contextlib, json, os, shutil, signal, subprocess, sys, time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)  # run with -I: the tools' own folder is not on the path
from library_lock import Busy, held  # noqa: E402
from removed import removed  # noqa: E402

# a release ships ShelfIndex as a program beside its sources; from source it is built with dotnet build -c Release
_PACKAGED = os.path.join(HERE, 'ShelfIndex', 'ShelfIndex.exe' if sys.platform.startswith('win') else 'ShelfIndex')
SHELF_INDEX_CMD = [_PACKAGED] if os.path.isfile(_PACKAGED) else ['dotnet', os.path.join(HERE, 'ShelfIndex', 'bin', 'Release', 'net10.0', 'ShelfIndex.dll')]
DDC_LIMIT = 30e9
GRACE = 60  # seconds an indexer and what it started get to end by themselves, once told to, before they are ended
# what stops a run. A hangup is one of them (there is none on Windows): the indexers run in a session of their own, so
# it reaches this program alone, and left to itself it would end the run on the spot with its indexer still writing
STOPS = [s for s in (signal.SIGTERM, signal.SIGINT, getattr(signal, 'SIGHUP', None)) if s is not None]


def cut_short(index):
    """True when an index.json is empty or does not end the way a JSON object does: what a write that was stopped
    half-way leaves. The app shows such a pack under "Not shown properly"; taking it for indexed here would leave it
    there for good, so it is indexed again. Only the end of the file is read: every pack is asked on every run, and
    the library may be on a network drive."""
    try:
        with open(index, 'rb') as f:
            f.seek(max(0, f.seek(0, os.SEEK_END) - 512))
            return not f.read().rstrip().endswith(b'}')
    except OSError:
        return False  # cannot tell (the drive, a permission): indexing again would not mend that


def dir_size(p):
    return sum(os.path.getsize(os.path.join(d, f)) for d, _, fs in os.walk(p) for f in fs if os.path.isfile(os.path.join(d, f)))


def run(cmd, log, timeout):
    """Runs cmd in its own process group, so that the editor or Blender it started can be stopped with it. However
    this returns (cmd ended, a timeout, or the run itself being stopped), nothing of cmd is left running: the library
    lock must not be given back, nor the pack scanned, while something of an indexer still writes."""
    global _in_run
    # From here to the end a stop does not cut in wherever it happens to arrive (between starting the process and
    # having it in hand, or in the middle of ending it, nobody would end what is left): stopped() only notes it,
    # and it is acted on below, once the group is gone.
    _in_run = True
    p = None
    try:
        p = subprocess.Popen(cmd, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
        until = time.monotonic() + timeout
        while not _stop_asked:
            try:
                return p.wait(timeout=0.2) == 0
            except subprocess.TimeoutExpired:
                if time.monotonic() > until:
                    log.write(f'\nTIMEOUT after {timeout}s\n')
                    return False
    finally:
        if p is not None:
            end_group(p, log)
        _in_run = False
        if _stop_asked:
            sys.exit(_stop_asked)


def end_group(p, log):
    """Ends what is left of the process group that p leads, and returns when no member is left. The group is asked
    even when p itself has ended: an indexer that is gone can leave the Blender or editor it started behind. What
    has not ended GRACE seconds after it was told to is ended by force."""
    if not hasattr(os, 'killpg'):  # Windows has no process groups: only the indexer itself can be ended from here
        if p.poll() is None:
            p.kill()
        p.wait()
        return

    def tell(sig):
        """Sends sig to every member (0: only asks whether there is one); False when none is left."""
        p.poll()  # collects the indexer once it has ended: until then it still counts as a member
        try:
            os.killpg(p.pid, sig)
        except ProcessLookupError:
            return False
        except PermissionError:
            pass  # there, but not ours to signal
        return True

    def left(seconds):
        until = time.monotonic() + seconds
        while tell(0):
            if time.monotonic() > until:
                return True
            time.sleep(0.05)
        return False

    if not tell(signal.SIGTERM) or not left(GRACE):
        return
    log.write(f'\nstill running {GRACE}s after it was told to end: ended by force\n')
    # what is still listed a while after this has ended and only waits for its parent to collect it (it writes
    # nothing), or is beyond anyone's reach: waiting longer would not change it
    if tell(signal.SIGKILL) and left(10):
        print('   something an indexer started could not be ended (see the pack\'s log)', flush=True)
        log.write('\nsome of it is still listed after being ended by force\n')


def scan(src, out, log):
    """Writes <out>/safety.json for the pack <src>. A scan that fails leaves no verdict, not an earlier one."""
    if run([sys.executable, '-I', os.path.join(HERE, 'safety_scan.py'), src, out], log, 600):
        return
    with contextlib.suppress(OSError):
        os.remove(os.path.join(out, 'safety.json'))
    print('   safety scan failed: the pack shows as not checked', flush=True)


_in_run = False  # run() has, or is about to have, a process to end before the run may end
_stop_asked = 0  # the exit code of a stop that arrived meanwhile


def stopped(sig=signal.SIGTERM, *_):
    """Ends the run through its finally blocks, with the exit code a shell gives for the signal (143, 130, 129).
    While run() is at work it does so itself, after it has ended what it started."""
    global _stop_asked
    for one in STOPS:
        signal.signal(one, signal.SIG_IGN)  # one is enough: a second must not cut the clean-up short
    _stop_asked = 128 + sig
    if not _in_run:
        sys.exit(_stop_asked)


def main():
    a = argparse.ArgumentParser()
    a.add_argument('--packs', required=True)
    a.add_argument('--index', required=True)
    a.add_argument('--host', default=os.path.expanduser('~/.cache/asset-shelf/host'))
    a.add_argument('--ready-file')
    a.add_argument('--order', help='a text file of pack folder names, indexed first in that order')
    a.add_argument('--limit', type=int, default=0)
    a.add_argument('--sounds', action='store_true', help='only measure the sounds of indexed Unreal packs not measured yet (or in --redo)')
    a.add_argument('--timeout', type=int, default=4 * 3600)
    a.add_argument('--embedded', action='store_true', help='with --unreal: only the pictures saved in the asset files')
    a.add_argument('--unreal', action='store_true',
                   help='index Unreal packs with Unreal itself (rendered pictures) instead of ShelfIndex, which needs no Unreal')
    a.add_argument('--redo', help='a text file of pack folder names to index again even though they have an index')
    a.add_argument('--kind', choices=['all', 'unreal', 'raw'], default='all',
                   help='only this kind of pack')
    o = a.parse_args()
    # stopped by its unit or by hand: leave through the finally blocks, so the indexer is stopped (run) and then
    # the library lock is given back
    for sig in STOPS:
        # (a hangup the run was started to ignore stays ignored: that is what nohup does)
        if sig in (signal.SIGTERM, signal.SIGINT) or signal.getsignal(sig) != signal.SIG_IGN:
            signal.signal(sig, stopped)
    try:
        with held(o.packs, 'measuring sounds' if o.sounds else 'index'):
            work(o)
    except Busy as e:
        print(e, flush=True)
        sys.exit(3)


def unreal_refusal(out):
    """Why the Unreal editor must not open the pack scanned into <out> ('' when it may)."""
    try:
        with open(os.path.join(out, 'safety.json'), encoding='utf-8') as f:
            s = json.load(f)
        level, complete = s['level'], s['complete']
    except (OSError, ValueError, KeyError, TypeError):
        return 'its safety scan gave no verdict'
    if level == 'danger':
        return 'the safety scan rates it "danger": it has files that run by themselves'
    if level not in ('ok', 'review') or complete is not True:
        return 'the safety scan could not look through all of it'
    return ''


def work(o):
    try:
        gone = removed(o.packs)
    except ValueError as e:  # as in the syncs: a list that cannot be read stops the run rather than letting packs back
        sys.exit(f'removed.json cannot be read ({e}): nothing indexed')
    names = sorted(os.listdir(o.packs))
    left = [n for n in names if n in gone]
    if left:  # what a removal that failed halfway left behind
        print('left alone, removed from the library on purpose:', ', '.join(left), flush=True)
        names = [n for n in names if n not in gone]
    if o.order and os.path.exists(o.order):
        first = [l.strip() for l in open(o.order) if l.strip() in names]
        names = first + [n for n in names if n not in set(first)]
    redo = {l.strip() for l in open(o.redo)} if o.redo else set()
    if o.sounds:
        return measure_sounds(o, names, redo)
    ddc = os.path.join(os.path.dirname(os.path.abspath(o.host)), 'ddc')
    done = failed = 0
    for n in names:
        src, out = os.path.join(o.packs, n), os.path.join(o.index, n)
        if os.path.exists(os.path.join(out, 'index.json')) and n not in redo and not cut_short(os.path.join(out, 'index.json')):
            continue
        if o.ready_file and os.path.isdir(os.path.join(src, 'unreal')) and not os.path.exists(os.path.join(src, o.ready_file)):
            continue  # still downloading
        ue = os.path.isdir(os.path.join(src, 'unreal', 'Content'))
        raw = os.path.isdir(os.path.join(src, 'raw'))
        if not ue and not raw or o.kind == 'unreal' and not ue or o.kind == 'raw' and ue:
            continue
        t0 = time.time()
        stale = os.path.join(out, 'safety.json')
        if os.path.exists(stale):
            os.remove(stale)  # whatever happens below, the previous verdict must not survive as current
        log = os.path.join(os.path.dirname(os.path.abspath(o.host)), 'logs', n + '.log')
        os.makedirs(os.path.dirname(log), exist_ok=True)
        print(time.strftime('%H:%M:%S'), 'START', n, 'unreal' if ue else 'raw', flush=True)
        with open(log, 'w') as f:
            # anything in the pack that can run code, before an indexer opens it: cheap (names and small text files).
            # For a raw pack this is not its verdict yet (the indexer unpacks its archives, and the scan after that
            # gives it): what is found now is in the log, and the result file goes to a folder that is thrown away.
            # Were it written to the index, a run that ended before the second scan would leave it there as final.
            first = out if ue else os.path.join(os.path.dirname(log), n + '.before-unpack')
            scan(src, first, f)
            if not ue:
                shutil.rmtree(first, ignore_errors=True)
                os.makedirs(out, exist_ok=True)  # the pack's index folder is there for the indexer, as it was before
            why = unreal_refusal(out) if ue and o.unreal else ''
            if ue and not o.unreal:
                ok = run([*SHELF_INDEX_CMD, '--pack', os.path.join(src, 'unreal'), '--out', out], f, o.timeout)
            elif why:
                # the editor runs a pack's start-up scripts and plugins; ShelfIndex (no --unreal) only reads files
                print(f'   not opened in Unreal: {why}. Index it without --unreal.', flush=True)
                ok = False
            elif ue:
                cmd = [sys.executable, '-I', os.path.join(HERE, 'index_pack.py'), '--host', o.host, '--pack', os.path.join(src, 'unreal'), '--out', out]
                if o.embedded:
                    cmd.append('--embedded')
                ok = run(cmd, f, o.timeout)
                if not ok:
                    print('   failed with pictures, retrying without', flush=True)
                    ok = run(cmd + ['--no-pictures'], f, o.timeout)
            else:
                ok = run([sys.executable, '-I', os.path.join(HERE, 'index_raw.py'), '--pack', os.path.join(src, 'raw'), '--out', out], f, o.timeout)
                # index_raw.py unpacked the pack's archives beside themselves, whether or not it got any further:
                # the first scan only saw their lists of names, the verdict must cover the files that are there now
                scan(src, out, f)
        ok = ok and os.path.exists(os.path.join(out, 'index.json'))
        if ok and ue and has_sounds(out):
            with open(log, 'a') as f:
                if not run([*SHELF_INDEX_CMD, 'sounds', '--pack', os.path.join(src, 'unreal'), '--out', out], f, o.timeout):
                    print('   sounds not measured (the pack still shows; its sounds have no measures)', flush=True)
        done += ok
        failed += not ok
        print(time.strftime('%H:%M:%S'), 'DONE ' if ok else 'FAIL ', n, f'{time.time() - t0:.0f}s', flush=True)
        if os.path.isdir(ddc) and dir_size(ddc) > DDC_LIMIT:
            shutil.rmtree(ddc)
            print('   cleared the derived-data cache', flush=True)
        if o.limit and done + failed >= o.limit:
            break
    print('INDEX LIBRARY DONE', done, 'indexed,', failed, 'failed', flush=True)


def has_sounds(out):
    try:
        with open(os.path.join(out, 'index.json'), encoding='utf-8') as f:
            return any(a.get('class') == 'SoundWave' for a in json.load(f).get('assets', []))
    except (OSError, ValueError):
        return False


def measure_sounds(o, names, redo):
    """--sounds: measures the sounds of indexed Unreal packs that have none measured yet (or are in --redo), without
    indexing anything again. --limit stops after that many packs."""
    done = 0
    for n in names:
        src, out = os.path.join(o.packs, n), os.path.join(o.index, n)
        if not os.path.isdir(os.path.join(src, 'unreal', 'Content')) or not has_sounds(out):
            continue
        if os.path.exists(os.path.join(out, 'sounds.json')) and n not in redo:
            continue
        t0 = time.time()
        ok = subprocess.run([*SHELF_INDEX_CMD, 'sounds', '--pack', os.path.join(src, 'unreal'), '--out', out], timeout=o.timeout).returncode == 0
        print(time.strftime('%H:%M:%S'), 'SOUNDS' if ok else 'FAIL  ', n, f'{time.time() - t0:.0f}s', flush=True)
        done += 1
        if o.limit and done >= o.limit:
            break
    print('MEASURE SOUNDS DONE', done, 'packs', flush=True)


if __name__ == '__main__':
    main()
