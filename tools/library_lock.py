#!/usr/bin/env python3
"""One writer at a time in a library: <packs>/.shelf-lock, held by whatever downloads into, indexes or removes from
the library (the sync tools, index_library.py, the app). Readers never take it.

    with held(packs, 'index'):      # raises Busy when someone else holds it
        ...

The file is one JSON object: {"host": ..., "pid": ..., "what": ..., "since": <seconds since 1970>, "start": ...}.
"start" tells the holder's process from any other that gets its pid later (see _start; left out where it cannot be
read). While it works, the holder sets the file's time to now every RENEW seconds: that is how another computer can
tell it is still there.

A lock is never taken from a holder that is alive. On the holder's own computer that is its process: while it runs
the lock holds, however old it is, and once it is gone the lock is free. A process with the holder's pid and another
"start" is not the holder (the computer was restarted, or the pid came round again): free as well. Where "start" is
missing or cannot be compared, any process with that pid keeps the lock, and the message names the file to delete if
no job is running. From another computer the process cannot be seen, so there the lock is free only when neither
"since" nor the file's time is within the last STALE seconds: its holder has not renewed it for that long (the
computers' clocks have to agree to well within that).
A file that does not read as a lock, and stays so for a moment, is a leftover. One that is there and cannot be read
(a share that fails) is not: it may be a live holder's, so the answer is Busy and nothing is taken away. A leftover
is taken over by one run at a time: whoever does it holds <packs>/.shelf-lock.take from its last look at the leftover
until its own lock is written, and the others get Busy meanwhile.
A tool started by the holder itself (the app runs the tools) passes: the holder's pid goes down in SHELF_LOCK_PID.
Letting go deletes the file only while it still names this run. app/LibraryLock.cs follows the same rules on the
same files (and one more: the app lives on after its jobs, so a lock with its own pid that it does not hold is a
leftover to it).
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
GUARD = 60  # a .shelf-lock.take this old was left by a run that died while it took a leftover over


class Busy(Exception):
    pass


def _text(path):
    """What the lock file holds: None when there is none. An OSError when it is there and cannot be read."""
    try:
        with open(path, encoding='utf-8', errors='replace') as f:
            return f.read()
    except FileNotFoundError:
        return None


def _unread(path, e):
    return Busy(f'the library lock {path} could not be read ({e.strerror or e}), so it may be held: nothing started. '
                'Try again; if it stays so and no job is running, delete that file')


def _own(path):
    """Whether the lock file names this run. No when that cannot be read: only a lock known to be ours is ours to
    renew or to take away."""
    with contextlib.suppress(OSError):
        return _mine(_record(_text(path) or ''))
    return False


def _time(path):
    """The file's time, None when there is no file (or no telling)."""
    with contextlib.suppress(OSError):
        return os.stat(path).st_mtime_ns
    return None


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
    given up as a leftover when it still does not read after a second. A file that cannot be read gets the same
    second (a share that drops out for a moment) and then is Busy: never a leftover."""
    for last in (False,) * 5 + (True,):
        try:
            text = _text(path)
        except OSError as e:
            if last:
                raise _unread(path, e) from None
        else:
            h = _record(text) if text else None
            if h or text is None or last:
                return h, text
        time.sleep(0.2)


def _mine(h):
    return bool(h) and h.get('host') == socket.gethostname() and int(h['pid']) == os.getpid()


def _stale(h, path):
    """Whether the lock h in the file at path is one nobody holds any more."""
    if h.get('host') != socket.gethostname():
        renewed = float(h['since'])
        with contextlib.suppress(OSError):
            renewed = max(renewed, os.stat(path).st_mtime)
        return time.time() - renewed > STALE
    pid = int(h['pid'])
    if not _alive(pid):
        return True
    # A process with that pid is there, however long it has been at work. After a restart of the computer, or once
    # the pids have come round, it can be another program, and that one would hold the library for good: the
    # holder's own start, as it wrote it into the lock, tells the two apart.
    was, now = h.get('start'), _start(pid)
    return bool(was and isinstance(was, str) and now and was != now)


def _sure(h):
    """Whether "held" is more than "some process has that pid": always from another computer (there the renewals
    say it), here only when the holder's start is in the lock and can be compared."""
    return h.get('host') != socket.gethostname() or bool(isinstance(h.get('start'), str) and h['start'] and _start(int(h['pid'])))


def _in_use(h, path):
    """The line for a run that is kept out: who holds the library and since when (with the day when that was not
    today), and the way out when the holder may be no holder at all."""
    try:
        at = time.localtime(float(h['since']))
        since = time.strftime('%H:%M', at) if at[:3] == time.localtime()[:3] else f"{at.tm_mday} {time.strftime('%b %H:%M', at)}"
    except (OverflowError, ValueError, OSError):  # a time no calendar has
        since = '?'
    said = f"the library is in use: {h.get('what')} on {h.get('host')} since {since}"
    if not _sure(h):
        said += f"; all that could be told is that a process numbered {h['pid']} exists: if no such job is running, delete {path}"
    return said


def holder(packs):
    """Who holds the library now ({"host", "pid", "what", "since"}), or None when it is free or the lock is stale.
    Busy when the lock file is there and cannot be read."""
    path = os.path.join(packs, NAME)
    h, _ = _read(path)
    return h if h and not _stale(h, path) else None


def _kernel32():
    import ctypes
    k = ctypes.WinDLL('kernel32', use_last_error=True)
    k.OpenProcess.restype = ctypes.c_void_p
    k.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
    k.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32)]
    k.GetProcessTimes.argtypes = [ctypes.c_void_p] + [ctypes.POINTER(ctypes.c_uint64)] * 4
    k.CloseHandle.argtypes = [ctypes.c_void_p]
    return ctypes, k


def _alive(pid):
    """Whether that process is still there. When it cannot be told the answer is yes: a lock is only taken over from
    a process that is surely gone."""
    if os.name != 'nt':
        try:
            os.kill(pid, 0)
        except (ProcessLookupError, OverflowError):  # (a number no process can have)
            return False
        except PermissionError:
            pass
        return True
    # Windows: os.kill(pid, 0) asks nothing there (0 is CTRL_C_EVENT, any other number ends the process)
    ctypes, k = _kernel32()
    handle = k.OpenProcess(0x1000, 0, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        return ctypes.get_last_error() != 87  # ERROR_INVALID_PARAMETER: no process has that number
    code = ctypes.c_uint32()
    told = k.GetExitCodeProcess(handle, ctypes.byref(code))
    k.CloseHandle(handle)
    return not told or code.value == 259  # STILL_ACTIVE; an ended process stays around while a handle to it is open


def _start(pid):
    """What tells the process with that pid from an earlier or a later one with the same pid, as text, or None where
    it cannot be read (macOS; a /proc that hides other users' processes). Linux: the id of this start of the
    computer, and the process's start time as the kernel counts it (field 22 of /proc/<pid>/stat). Windows: the
    process's creation time (a FILETIME). No clock is asked, so setting the computer's clock changes nothing, and
    app/LibraryLock.cs reads the very same numbers."""
    try:
        if sys.platform == 'linux':
            with open(f'/proc/{pid}/stat', 'rb') as f:
                ticks = int(f.read().rsplit(b')', 1)[1].split()[19])  # after "pid (name)", which may hold anything
            with open('/proc/sys/kernel/random/boot_id', encoding='ascii') as f:
                return f'{f.read().strip()}:{ticks}'
        if os.name == 'nt':
            ctypes, k = _kernel32()
            handle = k.OpenProcess(0x1000, 0, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
            if handle:
                made, ended, kernel, user = (ctypes.c_uint64() for _ in range(4))  # each a FILETIME: 64 bits
                told = k.GetProcessTimes(handle, ctypes.byref(made), ctypes.byref(ended), ctypes.byref(kernel), ctypes.byref(user))
                k.CloseHandle(handle)
                if told:
                    return str(made.value)
    except (OSError, ValueError, IndexError):
        pass
    return None


def _renew(path, stop):
    """The holder's side of "still there", run beside its work until stop is set. Only ever its own lock: one that
    was taken over meanwhile (this computer slept, or could not reach the folder, for longer than STALE) is not
    touched, and is said once."""
    said = False
    while not stop.wait(RENEW):
        try:
            text = _text(path)
        except OSError:
            continue  # it cannot be read just now (a share that dropped out): the next round asks again
        if text and not _mine(_record(text)):
            print(f'the library lock {path} is no longer this run\'s: it was not renewed for too long and another '
                  'run took the library', file=sys.stderr, flush=True)
            return
        if text:  # (no file: the next round asks again)
            now = time.time()  # this computer's clock, like "since": not the file server's
            try:
                os.utime(path, (now, now))
            except OSError as e:
                if not said:  # the next round tries again; where it never works, other computers see no renewals
                    print(f'the library lock {path} could not be renewed ({e}): if this goes on for {STALE // 60} minutes, '
                          'a run on another computer will take the library', file=sys.stderr, flush=True)
                said = True


@contextlib.contextmanager
def _taking(path):
    """Held by the one run that takes a leftover lock over, from its last look at the leftover until its own lock is
    written: <lock>.take, made the way a lock is (it fails when the file is there). Without it two runs that judged
    the same leftover could each take away what stood there and put their own lock down, the second one removing the
    first one's. A guard older than GUARD seconds was left by a run that died right here."""
    guard = path + '.take'
    exclusive = os.O_WRONLY | os.O_CREAT | os.O_EXCL
    try:
        fd = os.open(guard, exclusive, 0o644)
    except FileExistsError:
        with contextlib.suppress(OSError):
            if time.time() - os.stat(guard).st_mtime > GUARD:
                os.remove(guard)
        try:
            fd = os.open(guard, exclusive, 0o644)
        except FileExistsError:
            raise Busy('the library is being taken by another run just now') from None
    os.close(fd)
    began = time.time()
    with contextlib.suppress(OSError):
        os.utime(guard, (began, began))  # this computer's clock, not the file server's
    try:
        yield
    finally:
        # only our own: after GUARD seconds another run may have taken it for a dead run's and put its own there
        if time.time() - began < GUARD / 2:
            with contextlib.suppress(OSError):
                os.remove(guard)


def _write(path, what):
    """Puts this run's lock at path; Busy when a file is there already."""
    start = _start(os.getpid())  # asked first: the file is empty from the moment it is made until it is written
    try:
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o644)
    except FileExistsError:
        raise Busy('the library was taken by another run just now') from None
    with os.fdopen(fd, 'w', encoding='utf-8') as f:
        json.dump({'host': socket.gethostname(), 'pid': os.getpid(), 'what': what, 'since': time.time(), **({'start': start} if start else {})}, f)
    if not _own(path):
        # between making the file and writing it, it was empty: another run may have taken it for a leftover
        raise Busy('the library was taken by another run just now')


@contextlib.contextmanager
def held(packs, what):
    path = os.path.join(packs, NAME)
    when = _time(path)  # before it is read: a lock renewed or put there after this is not the file that was judged
    h, text = _read(path)
    if h and not _stale(h, path):
        if str(h.get('pid')) == os.environ.get('SHELF_LOCK_PID') and h.get('host') == socket.gethostname():
            yield  # started by the holder: its lock covers this run
            return
        raise Busy(_in_use(h, path))
    if text is None:
        _write(path, what)
    else:
        # a leftover. One run at a time takes one over, and only the very file that was judged is taken away: a run
        # that got there first has put its own lock in that place by now, and that one is not a leftover
        with _taking(path):
            try:
                same = _text(path) == text and _time(path) == when
            except OSError as e:
                raise _unread(path, e) from None
            if not same:
                raise Busy('the library was taken by another run just now')
            with contextlib.suppress(FileNotFoundError):
                os.remove(path)
            _write(path, what)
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
        if _own(path):
            with contextlib.suppress(OSError):
                os.remove(path)


def _check():
    import io, subprocess, tempfile
    global RENEW
    me, day = socket.gethostname(), 24 * 3600
    here = os.path.dirname(os.path.abspath(__file__))
    with tempfile.TemporaryDirectory() as d:
        path = os.path.join(d, NAME)

        def left(host, pid, since=0.0, renewed=0.0, what='made up', **more):
            """A lock file as someone else left it: taken `since` seconds ago, its time set `renewed` seconds ago."""
            with open(path, 'w', encoding='utf-8') as f:
                json.dump({'host': host, 'pid': pid, 'what': what, 'since': time.time() - since, **more}, f)
            os.utime(path, (time.time() - renewed,) * 2)

        def said(what='second'):
            """What a run that the holder did not start is told when it is kept out; '' when it gets the library."""
            mine = os.environ.pop('SHELF_LOCK_PID', None)
            try:
                with held(d, what):
                    return ''
            except Busy as e:
                return str(e)
            finally:
                if mine:
                    os.environ['SHELF_LOCK_PID'] = mine

        def refused(what='second'):
            return bool(said(what))

        def rival(what='rival'):
            """The same from another process, as two runs really are: what it was told."""
            code = 'import sys\nsys.path.insert(0, sys.argv[1])\nimport library_lock as L\ntry:\n    with L.held(sys.argv[2], sys.argv[3]):\n        pass\nexcept L.Busy as e:\n    print(e)'
            env = {k: v for k, v in os.environ.items() if k != 'SHELF_LOCK_PID'}
            return subprocess.run([sys.executable, '-I', '-c', code, here, d, what], env=env, capture_output=True, text=True, check=True).stdout.strip()

        with held(d, 'index'):
            assert holder(d)['what'] == 'index'
            with held(d, 'child of the holder'):  # SHELF_LOCK_PID is ours: passes
                pass
            assert holder(d), 'the child must not release the holder\'s lock'
            told = rival('sync')
            assert 'in use: index on ' + me in told, 'two holders: ' + told
            if _start(os.getpid()):  # the holder is known for sure: nobody is told to delete its lock
                assert _record(_text(path))['start'] == _start(os.getpid()) and 'delete' not in told, told
        assert holder(d) is None and not os.path.exists(path)

        # this computer: the process says it. Gone: free at once. There: held, however old the lock is (a first
        # index of a large library runs for longer than a day)
        gone = 2 ** 22 + 12345
        left(me, gone)
        assert holder(d) is None  # no such process
        with held(d, 'after a crash'):
            assert holder(d)['what'] == 'after a crash'
        assert not os.path.exists(path)
        other = subprocess.Popen([sys.executable, '-I', '-c', 'import sys; sys.stdin.read()'], stdin=subprocess.PIPE)
        try:
            began = _start(other.pid)
            left(me, other.pid, since=day + 3600, renewed=day + 3600, what='a long job', **({'start': began} if began else {}))
            told = said()
            assert holder(d)['what'] == 'a long job' and 'in use: a long job' in told, 'a lock was taken from a process that still runs'
            assert time.strftime('%b', time.localtime(time.time() - day - 3600)) in told, 'a lock from another day does not say the day: ' + told
            assert _record(_text(path))['what'] == 'a long job'
            # a lock that does not say when its holder started (an earlier version wrote it; a computer where that
            # cannot be read): any process with that pid keeps it, and the run that is kept out is told the way out
            left(me, other.pid, since=3 * day, renewed=3 * day, what='an old lock')
            told = said()
            assert holder(d) and 'in use: an old lock' in told and f'delete {path}' in told, told
            if began:
                left(me, other.pid, start=began)
                told = said()
                assert 'in use' in told and 'delete' not in told, 'a holder that is surely there, and its lock is to be deleted: ' + told
                # ... and one that does: a process that started at another moment is not the holder (the computer
                # was restarted, the pid came round), whatever it is
                left(me, other.pid, since=3 * day, renewed=3 * day, start=began + '0')
                assert holder(d) is None and not refused(), 'a leftover whose pid another program has now holds the library'
                assert not os.path.exists(path)
            else:
                print('library_lock.py: a process\'s start cannot be read here, telling a holder from a later process with its pid is not checked')
                os.remove(path)

            # a lock file that is there and cannot be read (a share that fails) is not a leftover: its holder may be
            # alive. Nothing is taken away, also not when it goes on failing; when it reads again it counts again
            if os.name != 'nt' and os.geteuid() != 0:  # (root reads everything)
                left(me, other.pid, what='behind a failing share', **({'start': began} if began else {}))
                os.chmod(path, 0)
                try:
                    told = said()
                    assert 'could not be read' in told and path in told, 'a lock that cannot be read was taken: ' + told
                    assert 'could not be read' in rival()
                    try:
                        holder(d)
                        raise AssertionError('a lock that cannot be read counts as free')
                    except Busy:
                        pass
                    back = threading.Timer(0.3, os.chmod, (path, 0o644))
                    back.start()
                    try:
                        assert 'in use: behind a failing share' in said(), 'a lock that read again after a moment'
                    finally:
                        back.join()
                finally:
                    os.chmod(path, 0o644)
                assert _record(_text(path))['what'] == 'behind a failing share'
                os.remove(path)
        finally:
            other.stdin.close()
            other.wait()

        # another computer: held while its holder renews it, free once that has stopped for STALE seconds
        left('elsewhere', 1, since=day, renewed=RENEW)
        assert holder(d) and refused(), 'a lock that is being renewed was taken'
        left('elsewhere', 1, since=RENEW, renewed=day)
        assert holder(d) and 'delete' not in said()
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
                err, sys.stderr = sys.stderr, io.StringIO()  # (first: the renewal may come round at once)
                try:
                    left('elsewhere', 1, renewed=day, what='the next holder')
                    time.sleep(0.5)
                    assert 'no longer' in sys.stderr.getvalue(), 'losing the lock is not said'
                finally:
                    sys.stderr = err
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
        # ... nor a lock that its holder on another computer renewed after it was judged not renewed for too long
        left('elsewhere', 1, since=STALE + 60, renewed=STALE + 60, what='renewed just now')
        real = _stale

        def judged_then_renewed(h, p):
            r = real(h, p)
            os.utime(p)
            return r
        globals()['_stale'] = judged_then_renewed
        try:
            assert refused()
        finally:
            globals()['_stale'] = real
        assert _record(_text(path))['what'] == 'renewed just now', 'a lock renewed meanwhile was taken away as a leftover'

        # ... and only one run at a time takes a leftover over. While this one is at it (it has looked for the last
        # time and now takes the leftover away), a second run that judged the same leftover gets Busy: it would take
        # the leftover away itself and put its lock down, and this run would then remove that lock for the leftover
        left(me, gone)
        real, met = os.remove, []

        def remove_with_a_rival(p, *a, **k):
            if p == path and not met:
                met.append(rival())
                met.append(_text(path))
            return real(p, *a, **k)
        before = _text(path)
        os.remove = remove_with_a_rival
        try:
            with held(d, 'the one that takes it over'):
                os.remove = real
                assert met and 'being taken' in met[0] and met[1] == before, f'two runs took the same leftover over: {met}'
                assert holder(d)['what'] == 'the one that takes it over' and not os.path.exists(path + '.take')
        finally:
            os.remove = real
        assert not os.path.exists(path)
        # a guard left by a run that died while it took a leftover over stands for GUARD seconds, not for good
        left(me, gone, what='a leftover')
        open(path + '.take', 'w').close()
        assert 'being taken' in said() and _record(_text(path))['what'] == 'a leftover' and os.path.exists(path + '.take')
        os.utime(path + '.take', (time.time() - GUARD - 5,) * 2)
        with held(d, 'after a dead take-over'):
            assert holder(d)['what'] == 'after a dead take-over' and not os.path.exists(path + '.take')
        # ... and a free library is taken without asking about it: the guard is for leftovers only
        open(path + '.take', 'w').close()
        assert not refused()
        os.remove(path + '.take')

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
