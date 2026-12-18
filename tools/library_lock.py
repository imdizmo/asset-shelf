#!/usr/bin/env python3
"""One writer at a time in a library: <packs>/.shelf-lock, held by whatever downloads into, indexes or removes from
the library (the sync tools, index_library.py, the app). Readers never take it.

    with held(packs, 'index'):      # raises Busy when someone else holds it
        ...

The file is one JSON object: {"host": ..., "pid": ..., "what": ..., "since": <seconds since 1970>}. While it works,
the holder sets the file's time to now every RENEW seconds: that is how another computer can tell it is still there.

A lock is never taken from a holder that is alive. On the holder's own computer that is its process: while there is
one with that pid the lock holds, however old it is, and once there is none it is free. From another computer the
process cannot be seen, so there the lock is free only when neither "since" nor the file's time is within the last
STALE seconds: its holder has not renewed it for that long (the computers' clocks have to agree to well within that).
A file that does not read as a lock, and stays so for a moment, is a leftover. A tool started by the holder itself
(the app runs the tools) passes: the holder's pid goes down in SHELF_LOCK_PID. Letting go deletes the file only while
it still names this run. app/LibraryLock.cs follows the same rules on the same file.
"""
import contextlib
import json
import os
import socket
import sys
import threading
import time

NAME = '.shelf-lock'
RENEW = 60  # seconds between two renewals by the holder
STALE = 3600  # another computer's lock not renewed for this long is free: sixty renewals missed


class Busy(Exception):
    pass


def _text(path):
    """What the lock file holds: None when there is none, '' when it cannot be read."""
    try:
        with open(path, encoding='utf-8', errors='replace') as f:
            return f.read()
    except FileNotFoundError:
        return None
    except OSError:
        return ''


def _record(text):
    """The lock that text spells, or None when it is not one."""
    try:
        h = json.loads(text)
        float(h['since']), int(h['pid'])
        return h
    except (ValueError, KeyError, TypeError, OverflowError):
        return None


def _read(path):
    """(the lock in the file, the file's text): (None, None) when there is no file, (None, text) for a file that
    does not read as a lock. A lock that is being taken right now is an empty file for a moment, so a file is only
    given up as a leftover when it still does not read after a second."""
    for last in (False,) * 5 + (True,):
        text = _text(path)
        h = _record(text) if text else None
        if h or text is None or last:
            return h, text
        time.sleep(0.2)


def _mine(h):
    return bool(h) and h.get('host') == socket.gethostname() and int(h['pid']) == os.getpid()


def _stale(h, path):
    """Whether the lock h in the file at path is one nobody holds any more."""
    if h.get('host') == socket.gethostname():
        return not _alive(int(h['pid']))  # the process itself says it, however long it has been at work
    renewed = float(h['since'])
    with contextlib.suppress(OSError):
        renewed = max(renewed, os.stat(path).st_mtime)
    return time.time() - renewed > STALE


def holder(packs):
    """Who holds the library now ({"host", "pid", "what", "since"}), or None when it is free or the lock is stale."""
    path = os.path.join(packs, NAME)
    h, _ = _read(path)
    return h if h and not _stale(h, path) else None


def _alive(pid):
    """Whether that process is still there. When it cannot be told the answer is yes: a lock is only taken over from
    a process that is surely gone."""
    if os.name != 'nt':
        try:
            os.kill(pid, 0)
        except ProcessLookupError:
            return False
        except PermissionError:
            pass
        return True
    # Windows: os.kill(pid, 0) asks nothing there (0 is CTRL_C_EVENT, any other number ends the process)
    import ctypes
    k = ctypes.WinDLL('kernel32', use_last_error=True)
    k.OpenProcess.restype = ctypes.c_void_p
    k.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
    k.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32)]
    k.CloseHandle.argtypes = [ctypes.c_void_p]
    handle = k.OpenProcess(0x1000, 0, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        return ctypes.get_last_error() != 87  # ERROR_INVALID_PARAMETER: no process has that number
    code = ctypes.c_uint32()
    told = k.GetExitCodeProcess(handle, ctypes.byref(code))
    k.CloseHandle(handle)
    return not told or code.value == 259  # STILL_ACTIVE; an ended process stays around while a handle to it is open


def _renew(path, stop):
    """The holder's side of "still there", run beside its work until stop is set. Only ever its own lock: one that
    was taken over meanwhile (this computer slept, or could not reach the folder, for longer than STALE) is not
    touched, and is said once."""
    said = False
    while not stop.wait(RENEW):
        text = _text(path)
        if text and not _mine(_record(text)):
            print(f'the library lock {path} is no longer this run\'s: it was not renewed for too long and another '
                  'run took the library', file=sys.stderr, flush=True)
            return
        if text:  # no file, or one that cannot be read just now (a share that dropped out): the next round asks again
            now = time.time()  # this computer's clock, like "since": not the file server's
            try:
                os.utime(path, (now, now))
            except OSError as e:
                if not said:  # the next round tries again; where it never works, other computers see no renewals
                    print(f'the library lock {path} could not be renewed ({e}): if this goes on for {STALE // 60} minutes, '
                          'a run on another computer will take the library', file=sys.stderr, flush=True)
                said = True


@contextlib.contextmanager
def held(packs, what):
    path = os.path.join(packs, NAME)
    h, text = _read(path)
    if h and not _stale(h, path):
        if str(h.get('pid')) == os.environ.get('SHELF_LOCK_PID') and h.get('host') == socket.gethostname():
            yield  # started by the holder: its lock covers this run
            return
        raise Busy(f"the library is in use: {h.get('what')} on {h.get('host')} since {time.strftime('%H:%M', time.localtime(float(h['since'])))}")
    if text is not None:
        # a leftover. Only the very file that was judged is taken away: a run that got there first has put its own
        # lock in that place by now, and that one is not a leftover
        if _text(path) != text:
            raise Busy('the library was taken by another run just now')
        with contextlib.suppress(FileNotFoundError):
            os.remove(path)
    try:
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o644)
    except FileExistsError:
        raise Busy('the library was taken by another run just now') from None
    with os.fdopen(fd, 'w', encoding='utf-8') as f:
        json.dump({'host': socket.gethostname(), 'pid': os.getpid(), 'what': what, 'since': time.time()}, f)
    if not _mine(_record(_text(path) or '')):
        # between making the file and writing it, it was empty: another run may have taken it for a leftover
        raise Busy('the library was taken by another run just now')
    os.environ['SHELF_LOCK_PID'] = str(os.getpid())
    stop = threading.Event()
    renewing = threading.Thread(target=_renew, args=(path, stop), daemon=True)
    renewing.start()
    try:
        yield
    finally:
        stop.set()
        renewing.join(10)  # not for ever: it may be stuck on a share that is gone, and it never deletes anything
        os.environ.pop('SHELF_LOCK_PID', None)
        # only our own: another run may hold the library by now (see _renew)
        if _mine(_record(_text(path) or '')):
            with contextlib.suppress(OSError):
                os.remove(path)


def _check():
    import io, tempfile
    global RENEW
    me, day = socket.gethostname(), 24 * 3600
    with tempfile.TemporaryDirectory() as d:
        path = os.path.join(d, NAME)

        def left(host, pid, since=0.0, renewed=0.0, what='made up'):
            """A lock file as someone else left it: taken `since` seconds ago, its time set `renewed` seconds ago."""
            with open(path, 'w', encoding='utf-8') as f:
                json.dump({'host': host, 'pid': pid, 'what': what, 'since': time.time() - since}, f)
            os.utime(path, (time.time() - renewed,) * 2)

        def refused(what='second'):
            """Whether a run that the holder did not start is kept out."""
            mine = os.environ.pop('SHELF_LOCK_PID', None)
            try:
                with held(d, what):
                    return False
            except Busy:
                return True
            finally:
                if mine:
                    os.environ['SHELF_LOCK_PID'] = mine

        with held(d, 'index'):
            assert holder(d)['what'] == 'index'
            with held(d, 'child of the holder'):  # SHELF_LOCK_PID is ours: passes
                pass
            assert holder(d), 'the child must not release the holder\'s lock'
            assert refused('sync'), 'two holders'
        assert holder(d) is None and not os.path.exists(path)

        # this computer: the process says it. Gone: free at once. There: held, however old the lock is (a first
        # index of a large library runs for longer than a day)
        gone = 2 ** 22 + 12345
        left(me, gone)
        assert holder(d) is None  # no such process
        with held(d, 'after a crash'):
            assert holder(d)['what'] == 'after a crash'
        assert not os.path.exists(path)
        left(me, os.getpid(), since=day + 3600, renewed=day + 3600, what='a long job')
        assert holder(d)['what'] == 'a long job' and refused(), 'a lock was taken from a process that still runs'
        assert _record(_text(path))['what'] == 'a long job'

        # another computer: held while its holder renews it, free once that has stopped for STALE seconds
        left('elsewhere', 1, since=day, renewed=RENEW)
        assert holder(d) and refused(), 'a lock that is being renewed was taken'
        left('elsewhere', 1, since=RENEW, renewed=day)
        assert holder(d) and refused()
        left('elsewhere', 1, since=STALE + 60, renewed=STALE + 60)
        assert holder(d) is None and not refused()
        assert not os.path.exists(path)

        # the holder renews its own lock while it works, and only its own
        RENEW, usual = 0.05, RENEW
        try:
            with held(d, 'a long job'):
                for _ in range(3):  # more than once
                    os.utime(path, (time.time() - day,) * 2)
                    for _ in range(200):
                        if time.time() - os.stat(path).st_mtime < 60:
                            break
                        time.sleep(0.05)
                    assert time.time() - os.stat(path).st_mtime < 60, 'the holder did not renew its lock'
                # another run took the library meanwhile (it saw this one as gone): its lock is neither renewed nor
                # taken away by this one, during the work or at its end
                left('elsewhere', 1, renewed=day, what='the next holder')
                said, sys.stderr = sys.stderr, io.StringIO()
                try:
                    time.sleep(0.5)
                    assert 'no longer' in sys.stderr.getvalue(), 'losing the lock is not said'
                finally:
                    sys.stderr = said
                assert time.time() - os.stat(path).st_mtime > 3600, 'another holder\'s lock was renewed'
            assert _record(_text(path))['what'] == 'the next holder', 'letting go took another holder\'s lock away'
        finally:
            RENEW = usual
        os.remove(path)

        # taking a leftover over: two runs see the same one, and the second must not take away the lock the first
        # has put there since
        left(me, gone)
        real = _read

        def read_then_beaten(p):
            r = real(p)
            left('elsewhere', 1, what='got there first')
            return r
        globals()['_read'] = read_then_beaten
        try:
            assert refused()
        finally:
            globals()['_read'] = real
        assert _record(_text(path))['what'] == 'got there first', 'a fresh lock was taken away as a leftover'

        # a file that does not read as a lock is a leftover only when it stays that way: one that is being written
        # right now is empty for a moment
        with open(path, 'w') as f:
            f.write('{broken')
        assert holder(d) is None
        with held(d, 'after a broken file'):
            pass
        assert not os.path.exists(path)
        open(path, 'w').close()
        writer = threading.Timer(0.3, left, ('elsewhere', 1), {'what': 'just taken'})
        writer.start()
        try:
            assert (holder(d) or {}).get('what') == 'just taken', 'a lock that was being written was read as a leftover'
        finally:
            writer.join()
        if os.name != 'nt':  # (a file that is open cannot be taken away on Windows)
            # ... and when another run did take the empty file for a leftover, the one that was writing it finds out
            os.remove(path)
            real = os.open

            def open_then_replaced(p, flags, mode=0o777):
                fd = real(p, flags, mode)
                if p == path:
                    os.remove(path)
                    left('elsewhere', 1, what='took the empty file')
                return fd
            os.open = open_then_replaced
            try:
                assert refused()
            finally:
                os.open = real
            assert _record(_text(path))['what'] == 'took the empty file'
    print('library_lock.py: ok')


if __name__ == '__main__':
    _check()
