#!/usr/bin/env python3
"""One writer at a time in a library: <packs>/.shelf-lock, held by whatever downloads into, indexes or removes from
the library (the sync tools, index_library.py, the app). Readers never take it.

    with held(packs, 'index'):      # raises Busy when someone else holds it
        ...

The file is one JSON object: {"host": ..., "pid": ..., "what": ..., "since": <seconds since 1970>}. A lock left by a
process that is gone (same computer, no such pid) or older than STALE seconds is taken over. A tool started by the
holder itself (the app runs the tools) passes: the holder's pid goes down in SHELF_LOCK_PID.
"""
import contextlib
import json
import os
import socket
import time

NAME = '.shelf-lock'
STALE = 24 * 3600


class Busy(Exception):
    pass


def holder(packs):
    """Who holds the library now ({"host", "pid", "what", "since"}), or None when it is free or the lock is stale."""
    try:
        with open(os.path.join(packs, NAME), encoding='utf-8') as f:
            h = json.load(f)
        since, pid = float(h['since']), int(h['pid'])
    except (OSError, ValueError, KeyError, TypeError):
        return None
    if time.time() - since > STALE:
        return None
    if h.get('host') == socket.gethostname() and not _alive(pid):
        return None
    return h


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


@contextlib.contextmanager
def held(packs, what):
    path = os.path.join(packs, NAME)
    h = holder(packs)
    mine = str(os.getpid())
    if h and str(h.get('pid')) == os.environ.get('SHELF_LOCK_PID') and h.get('host') == socket.gethostname():
        yield  # started by the holder: its lock covers this run
        return
    if h:
        raise Busy(f"the library is in use: {h.get('what')} on {h.get('host')} since {time.strftime('%H:%M', time.localtime(float(h['since'])))}")
    with contextlib.suppress(FileNotFoundError):
        os.remove(path)  # free or stale
    try:
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o644)
    except FileExistsError:
        raise Busy('the library was taken by another run just now') from None
    with os.fdopen(fd, 'w', encoding='utf-8') as f:
        json.dump({'host': socket.gethostname(), 'pid': os.getpid(), 'what': what, 'since': time.time()}, f)
    os.environ['SHELF_LOCK_PID'] = mine
    try:
        yield
    finally:
        os.environ.pop('SHELF_LOCK_PID', None)
        with contextlib.suppress(OSError):
            os.remove(path)


def _check():
    import tempfile
    with tempfile.TemporaryDirectory() as d:
        with held(d, 'index'):
            assert holder(d)['what'] == 'index'
            with held(d, 'child of the holder'):  # SHELF_LOCK_PID is ours: passes
                pass
            assert holder(d), 'the child must not release the holder\'s lock'
            os.environ.pop('SHELF_LOCK_PID')
            try:
                with held(d, 'sync'):
                    raise AssertionError('two holders')
            except Busy:
                pass
            os.environ['SHELF_LOCK_PID'] = str(os.getpid())
        assert holder(d) is None and not os.path.exists(os.path.join(d, NAME))
        json.dump({'host': socket.gethostname(), 'pid': 2 ** 22 + 12345, 'what': 'gone', 'since': time.time()}, open(os.path.join(d, NAME), 'w'))
        assert holder(d) is None  # no such process
        with held(d, 'after a crash'):
            pass
        json.dump({'host': 'elsewhere', 'pid': 1, 'what': 'old', 'since': time.time() - STALE - 1}, open(os.path.join(d, NAME), 'w'))
        assert holder(d) is None  # too old
        open(os.path.join(d, NAME), 'w').write('{broken')
        assert holder(d) is None
    print('library_lock.py: ok')


if __name__ == '__main__':
    _check()
