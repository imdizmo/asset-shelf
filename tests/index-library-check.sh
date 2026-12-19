#!/usr/bin/env bash
# index_library.py and index_pack.py on a made-up library, with no Unreal, Blender or ShelfIndex: the indexers are
# stand-ins, the safety scan and the library lock are the real ones. Checks that a run waits its turn (exit code 3
# while another job holds the library), that a stopped run stops its indexer before it gives the library back (told
# to end, or its terminal gone: a hangup; not when it was started with nohup), that
# what an indexer left running is ended before the run goes on (by force when it does not listen), that a stop
# arriving while an indexer is being started still stops it, that removed packs are left alone, that every pack is
# scanned before an indexer opens it and a raw pack again after its archives were unpacked, that a raw pack has no
# verdict until that second scan is done, that --unreal refuses a pack rated "danger", that a Python folder is never
# linked into the host project, that export_fbx.py --open starts the editor on a project of its own and one window at
# a time, and that index_pack.py and export_fbx.py load where there is no fcntl (Windows).
set -euo pipefail
command -v python3 >/dev/null || { echo "skipped: python3 is not installed"; exit 0; }
root="$(cd "$(dirname "$0")/.." && pwd)"
s="${SHELF_SCRATCH:-$HOME/.cache/asset-shelf/scratch}/index-library-check"
rm -rf "${s:?}"; mkdir -p "$s/empty/packs/NotAPack_1" "$s/empty/index"
ok() { echo "ok $1"; }
fail() { echo "FAILED: $1"; exit 1; }
# arguments: environment for the tool, as NAME=value
index() { env -u SHELF_LOCK_PID "$@" python3 -I "$root/tools/index_library.py" --packs "$s/empty/packs" --index "$s/empty/index" --host "$s/host"; }

# the lock, with the tool as it is started for real (the library has nothing to index, so no indexer starts);
# this shell stands for the other job: it is alive, and it is not the one that started the tool
echo "{\"host\": \"$(python3 -I -c 'import socket; print(socket.gethostname())')\", \"pid\": $$, \"what\": \"sync\", \"since\": $(date +%s)}" > "$s/empty/packs/.shelf-lock"
code=0; out=$(index) || code=$?
[[ $code == 3 && $out == *"in use: sync"* && $out != *"INDEX LIBRARY DONE"* && -f "$s/empty/packs/.shelf-lock" ]] || fail "a held library: exit code $code, said: $out"
ok "a held library: says so, exit code 3"
out=$(index SHELF_LOCK_PID=$$)
[[ $out == "INDEX LIBRARY DONE 0 indexed, 0 failed" && -f "$s/empty/packs/.shelf-lock" ]] || fail "started by the holder: $out"
ok "started by the holder: runs, and leaves the holder's lock"
rm "$s/empty/packs/.shelf-lock"
out=$(index)
[[ $out == "INDEX LIBRARY DONE 0 indexed, 0 failed" && ! -e "$s/empty/packs/.shelf-lock" ]] || fail "a free library: $out"
ok "a free library: runs, and gives the lock back"

# stopped in mid-run (SIGTERM, or a hangup: the terminal closed, the ssh session dropped): the indexer and what it
# started are stopped, and only then the lock is given back. The indexer is a real process here: a stand-in for
# index_raw.py that starts a child of its own (as Blender would be) and waits; the scan is the real one.
mkdir -p "$s/stop/packs/Loose_1/raw" "$s/stop/tools"
cp "$root/tools/safety_scan.py" "$s/stop/tools/"
cat > "$s/stop/tools/index_raw.py" <<'PY'
import os, subprocess, sys, time
out = sys.argv[sys.argv.index('--out') + 1]
child = subprocess.Popen([sys.executable, '-I', '-c', 'import time; time.sleep(60)'])
with open(os.path.join(out, 'pids.part'), 'w') as f:
    f.write(f'{os.getpid()} {child.pid}\n')
os.replace(os.path.join(out, 'pids.part'), os.path.join(out, 'pids'))
time.sleep(60)
PY
alive() { local st; st=$(ps -o stat= -p "$1" 2>/dev/null) || return 1; [[ -n $st && $st != Z* ]]; }  # a zombie is gone
pid=""; indexer=""; child=""
trap 'kill $pid $indexer $child 2>/dev/null || true' EXIT  # whatever goes wrong below, nothing stays running
# arguments: a program to start the run through, if any (nohup). Sets pid, indexer and child once the indexer works.
start_run() {
  rm -rf "${s:?}/stop/index"
  env -u SHELF_LOCK_PID "$@" python3 -I -c 'import sys
sys.path.insert(0, sys.argv[1])
import index_library
index_library.HERE = sys.argv[2] + "/stop/tools"
sys.argv = ["index_library.py", "--packs", sys.argv[2] + "/stop/packs", "--index", sys.argv[2] + "/stop/index", "--host", sys.argv[2] + "/host"]
index_library.main()' "$root/tools" "$s" >/dev/null 2>&1 &
  pid=$!; indexer=""; child=""
  for _ in $(seq 100); do [[ -f "$s/stop/index/Loose_1/pids" ]] && break; sleep 0.1; done
  [[ -f "$s/stop/index/Loose_1/pids" ]] || { kill "$pid" 2>/dev/null || true; fail "the indexer of a run did not start (see $s/logs)"; }
  read -r indexer child < "$s/stop/index/Loose_1/pids"
  [[ -f "$s/stop/packs/.shelf-lock" ]] && alive "$indexer" && alive "$child" || { kill "$pid" "$indexer" "$child" 2>/dev/null || true; fail "a run does not hold the lock while its indexer works"; }
}
# arguments: the signal, the exit code a shell gives for it, what to call it
stopped_by() {
  start_run
  kill "-$1" "$pid"; code=0; wait "$pid" || code=$?
  # the indexer itself is gone the moment the run ends; its child may take a moment to be collected
  left=""; alive "$indexer" && left="the indexer"
  for _ in $(seq 50); do alive "$child" || break; sleep 0.1; done
  alive "$child" && left="$left what the indexer started"
  [[ -z $left ]] || { kill "$indexer" "$child" 2>/dev/null || true; fail "$3: still running: $left"; }
  [[ $code == "$2" && ! -e "$s/stop/packs/.shelf-lock" ]] || fail "$3: exit code $code, lock left: $(ls -A "$s/stop/packs")"
  ok "$3: stops its indexer, then gives the lock back"
  # the scan before the indexer found nothing, but the pack was never scanned after unpacking: that is no verdict
  [[ ! -e "$s/stop/index/Loose_1/safety.json" && ! -e "$s/logs/Loose_1.before-unpack" ]] || fail "$3: the scan from before unpacking was left as the pack's verdict"
  ok "$3: the pack is left without a verdict, not with the one from before unpacking"
}
stopped_by TERM 143 "stopped in mid-run"
stopped_by HUP 129 "its terminal gone in mid-run (a hangup)"
# started with nohup, a run is meant to go on when its terminal goes: the hangup does not stop it, a stop still does
if command -v nohup >/dev/null; then
  start_run nohup
  kill -HUP "$pid"; sleep 0.5
  alive "$pid" && alive "$indexer" && [[ -f "$s/stop/packs/.shelf-lock" ]] || { kill "$pid" "$indexer" "$child" 2>/dev/null || true; fail "a run started with nohup was stopped by a hangup"; }
  kill -TERM "$pid"; code=0; wait "$pid" || code=$?
  for _ in $(seq 50); do alive "$child" || break; sleep 0.1; done
  [[ $code == 143 && ! -e "$s/stop/packs/.shelf-lock" ]] && ! alive "$indexer" && ! alive "$child" || { kill "$indexer" "$child" 2>/dev/null || true; fail "a run started with nohup: stopped with exit code $code, something left"; }
  ok "started with nohup: a hangup does not stop the run, a stop does"
fi
trap - EXIT

# an indexer that ends and leaves something running (as Blender would be): the run ends it before it scans the pack
# and gives the library back; what does not listen is ended by force. The stand-in starts two helpers, one that
# notes whether the library was still held when it was told to end, one that does not listen at all, waits until
# both are ready, writes its index and ends.
mkdir -p "$s/left/packs/Loose_1/raw" "$s/left/tools"
cp "$root/tools/safety_scan.py" "$s/left/tools/"
cat > "$s/left/tools/index_raw.py" <<'PY'
import os, subprocess, sys, time
out = sys.argv[sys.argv.index('--out') + 1]
lock = os.path.join(os.path.dirname(os.path.dirname(sys.argv[sys.argv.index('--pack') + 1])), '.shelf-lock')
listens = """import os, signal, sys, time
def told(*_):
    with open(sys.argv[1] + '/told', 'w') as f:
        f.write('held' if os.path.exists(sys.argv[2]) else 'given back')
    sys.exit(0)
signal.signal(signal.SIGTERM, told)
open(sys.argv[1] + '/ready-1', 'w').close()
time.sleep(60)"""
deaf = """import signal, sys, time
signal.signal(signal.SIGTERM, signal.SIG_IGN)
open(sys.argv[1] + '/ready-2', 'w').close()
time.sleep(60)"""
os.makedirs(out, exist_ok=True)
pids = [subprocess.Popen([sys.executable, '-I', '-c', code, out, lock]).pid for code in (listens, deaf)]
for _ in range(200):
    if os.path.exists(out + '/ready-1') and os.path.exists(out + '/ready-2'):
        break
    time.sleep(0.05)
with open(os.path.join(out, 'index.json'), 'w') as f:
    f.write('{"assets": []}')
with open(os.path.join(out, 'pids'), 'w') as f:
    f.write(' '.join(map(str, pids)) + '\n')
PY
one=""; two=""
trap 'kill -9 $one $two 2>/dev/null || true' EXIT
code=0; out=$(env -u SHELF_LOCK_PID python3 -I -c 'import sys
sys.path.insert(0, sys.argv[1])
import index_library
index_library.HERE = sys.argv[2] + "/left/tools"
index_library.GRACE = 1
sys.argv = ["index_library.py", "--packs", sys.argv[2] + "/left/packs", "--index", sys.argv[2] + "/left/index", "--host", sys.argv[2] + "/host"]
index_library.main()' "$root/tools" "$s") || code=$?
[[ -f "$s/left/index/Loose_1/pids" ]] || fail "an indexer that leaves helpers: it did not run (exit code $code): $out"
read -r one two < "$s/left/index/Loose_1/pids"
left=""; alive "$one" && left="the helper that listens"; alive "$two" && left="$left the helper that does not"
[[ -z $left ]] || { kill -9 "$one" "$two" 2>/dev/null || true; fail "an indexer that ended left something running, and the run went on: $left"; }
[[ $code == 0 && $out == *"INDEX LIBRARY DONE 1 indexed, 0 failed" && ! -e "$s/left/packs/.shelf-lock" ]] || fail "an indexer that leaves helpers: exit code $code, said: $out"
ok "what an indexer left running is ended before the run goes on"
[[ "$(cat "$s/left/index/Loose_1/told" 2>/dev/null)" == held ]] || fail "the helper was not told to end while the library was held: $(cat "$s/left/index/Loose_1/told" 2>&1)"
ok "... while the library is still held"
grep -q "ended by force" "$s/logs/Loose_1.log" || fail "the helper that does not listen was not ended by force: $(cat "$s/logs/Loose_1.log")"
ok "... and by force when it does not listen"
grep -q '"level": "ok"' "$s/left/index/Loose_1/safety.json" || fail "the pack was not scanned after its indexer was done"
trap - EXIT

python3 -I - "$root/tools" "$s" <<'PY'
import contextlib, io, json, os, signal, subprocess, sys, time, types, zipfile
tools, s = sys.argv[1], sys.argv[2]
sys.path.insert(0, tools)
import index_library, index_pack, library_lock

# an indexer that runs past its time is stopped, and the pack counts as failed
started, stop_at_start = [], False
def start(*args, **more):
    p = subprocess.Popen(*args, **more)
    started.append(p)
    if stop_at_start:
        index_library.stopped(signal.SIGTERM, None)
    return p
index_library.subprocess = types.SimpleNamespace(Popen=start, TimeoutExpired=subprocess.TimeoutExpired, STDOUT=subprocess.STDOUT)
with open(os.path.join(s, 'start.log'), 'w+') as log:
    assert index_library.run([sys.executable, '-I', '-c', 'import time; time.sleep(60)'], log, 0.5) is False
    log.seek(0)
    assert 'TIMEOUT' in log.read() and started.pop().poll() is not None, 'an indexer that ran past its time is still running'
with open(os.path.join(s, 'start.log'), 'w') as log:
    assert index_library.run([sys.executable, '-I', '-c', ''], log, 60) is True and started.pop().poll() == 0
    assert index_library.run([sys.executable, '-I', '-c', 'raise SystemExit(4)'], log, 60) is False and started.pop().poll() == 4
print('ok an indexer that runs past its time is stopped')

# a stop that arrives while an indexer is being started (the process is there, run() does not have it in hand yet)
# still stops it: the run ends only after that
stop_at_start = True
t0 = time.monotonic()
try:
    with open(os.path.join(s, 'start.log'), 'w') as log:
        index_library.run([sys.executable, '-I', '-c', 'import time; time.sleep(60)'], log, 60)
    raise AssertionError('a stop during the start of an indexer did not end the run')
except SystemExit as e:
    assert e.code == 143, e.code
finally:
    for p in started:
        if p.poll() is None:
            p.kill()
            raise AssertionError('a stop during the start of an indexer left it running')
    index_library.subprocess, index_library._stop_asked = subprocess, 0
assert len(started) == 1 and time.monotonic() - t0 < 30
# ... and one that arrives while nothing is running ends the run there and then (Ctrl+C: 130)
try:
    index_library.stopped(signal.SIGINT, None)
    raise AssertionError('a stop between two packs did not end the run')
except SystemExit as e:
    assert e.code == 130, e.code
index_library._stop_asked = 0
signal.signal(signal.SIGTERM, signal.SIG_DFL)
signal.signal(signal.SIGINT, signal.default_int_handler)
signal.signal(signal.SIGHUP, signal.SIG_DFL)
print('ok a stop that arrives while an indexer is being started still stops it')

def make(rel, body=''):
    p = os.path.join(s, 'lib', 'packs', rel)
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, 'w') as f:
        f.write(body)

make('Loose_1/raw/model.obj')
make('Gone_2/raw/model.obj')                         # on the removed list: what a failed removal left behind
make('Startup_3/unreal/Content/Meshes/SM_A.uasset')
make('Startup_3/unreal/Content/Python/init_unreal.py', 'import os')
make('Plain_4/unreal/Content/Meshes/SM_B.uasset')
make('removed.json', json.dumps({'Gone_2': {'title': 'Gone', 'removed': '2026-01-01'}}))
packs, index = os.path.join(s, 'lib', 'packs'), os.path.join(s, 'lib', 'index')
# a raw pack whose archive holds what its list of names does not give away: a config with start-up commands
make('Zipped_6/raw/fbx/readme.txt')
with zipfile.ZipFile(os.path.join(packs, 'Zipped_6', 'raw', 'fbx', 'kit.zip'), 'w') as z:
    z.writestr('model.fbx', 'x')
    z.writestr('Proj/Config/DefaultEngine.ini', '[x]\n+ExecCmds=py a.py\n')

def level(pack):
    """The pack's verdict as every reader finds it; None: not checked."""
    try:
        with open(os.path.join(index, pack, 'safety.json')) as f:
            return json.load(f)['level']
    except FileNotFoundError:
        return None

calls, before, second_scan_fails, stopped_after_indexer = [], {}, False, False
def stand_in(cmd, log, timeout):
    """The real safety scan; an indexer only writes an empty index, and notes that the library was held meanwhile.
    The one for raw packs unpacks their zips beside themselves first, as index_raw.py does."""
    tool = next(os.path.basename(c) for c in cmd if c.endswith(('.py', '.dll')) or 'ShelfIndex' in os.path.basename(c))
    pack = next(n for n in os.listdir(packs) if any(n in c.split(os.sep) for c in cmd))
    again = (tool, pack) in calls
    calls.append((tool, pack))
    assert (library_lock.holder(packs) or {}).get('what') == 'index', 'the library is not held during the run'
    if tool == 'safety_scan.py':
        if again and stopped_after_indexer:
            sys.exit(143)
        return not (again and second_scan_fails) and subprocess.run(cmd, stdout=log, stderr=subprocess.STDOUT).returncode == 0
    before[pack] = level(pack)
    if tool == 'index_raw.py':
        for d, _, files in os.walk(cmd[cmd.index('--pack') + 1]):
            for f in files:
                if f.endswith('.zip') and not os.path.isdir(os.path.join(d, f[:-4])):
                    with zipfile.ZipFile(os.path.join(d, f)) as z:
                        z.extractall(os.path.join(d, f[:-4]))
    out = cmd[cmd.index('--out') + 1]
    os.makedirs(out, exist_ok=True)
    with open(os.path.join(out, 'index.json'), 'w') as f:
        json.dump({'assets': []}, f)
    return True
index_library.run = stand_in

def run(*args):
    del calls[:]
    sys.argv = ['index_library.py', '--packs', packs, '--index', index, '--host', os.path.join(s, 'host'), *args]
    text = io.StringIO()
    with contextlib.redirect_stdout(text):
        index_library.main()
    return text.getvalue().splitlines()

lines = run('--unreal')
assert lines[-1] == 'INDEX LIBRARY DONE 3 indexed, 1 failed', lines
assert calls == [('safety_scan.py', 'Loose_1'), ('index_raw.py', 'Loose_1'), ('safety_scan.py', 'Loose_1'),
                 ('safety_scan.py', 'Plain_4'), ('index_pack.py', 'Plain_4'), ('safety_scan.py', 'Startup_3'),
                 ('safety_scan.py', 'Zipped_6'), ('index_raw.py', 'Zipped_6'), ('safety_scan.py', 'Zipped_6')], calls
print('ok every pack is scanned before its indexer starts')
assert level('Zipped_6') == 'danger' and level('Loose_1') == 'ok'
print('ok a raw pack is scanned again after its archives were unpacked')
# while its indexer works a raw pack has no verdict (the scan before unpacking is not one); an Unreal pack, which
# nothing unpacks, has its own, and --unreal goes by it
assert before == {'Loose_1': None, 'Zipped_6': None, 'Plain_4': 'ok'}, before
with open(os.path.join(s, 'logs', 'Zipped_6.log')) as f:
    assert 'Zipped_6: review' in f.read(), 'what the scan before unpacking found is not in the log'
print('ok a raw pack has no verdict before the scan after unpacking')
assert level('Startup_3') == 'danger' and not os.path.exists(os.path.join(index, 'Startup_3', 'index.json'))
assert any('not opened in Unreal' in l and 'danger' in l for l in lines), lines
print('ok --unreal does not open a pack rated "danger"')
assert not os.path.exists(os.path.join(index, 'Gone_2')) and any(l.startswith('left alone') and 'Gone_2' in l for l in lines), lines
print('ok a removed pack is left alone')
assert library_lock.holder(packs) is None and not os.path.exists(os.path.join(packs, library_lock.NAME))
print('ok the library is held for the run and given back after it')

# without --unreal nothing of the pack is run, so the same pack is indexed (and still scanned first)
lines = run()
assert lines[-1] == 'INDEX LIBRARY DONE 1 indexed, 0 failed' and [p for _, p in calls] == ['Startup_3', 'Startup_3'] and calls[0][0] == 'safety_scan.py', (lines, calls)
print('ok without --unreal the same pack is indexed')

# a run that ends between the two scans of a raw pack (stopped, here right after the indexer) leaves it not checked:
# neither the verdict of an earlier run nor the one from before unpacking stands
with open(os.path.join(s, 'redo.txt'), 'w') as f:
    f.write('Loose_1\n')
assert level('Loose_1') == 'ok'
stopped_after_indexer = True
try:
    run('--redo', os.path.join(s, 'redo.txt'))
    raise AssertionError('the stand-in did not stop the run')
except SystemExit as e:
    assert e.code == 143 and [t for t, _ in calls] == ['safety_scan.py', 'index_raw.py', 'safety_scan.py'], (e.code, calls)
stopped_after_indexer = False
assert level('Loose_1') is None and os.path.exists(os.path.join(index, 'Loose_1', 'index.json')), os.listdir(os.path.join(index, 'Loose_1'))
assert not [n for n in os.listdir(os.path.join(s, 'logs')) if n.endswith('.before-unpack')], os.listdir(os.path.join(s, 'logs'))
assert library_lock.holder(packs) is None
print('ok a run that ends between the two scans of a raw pack leaves it not checked')
lines = run('--redo', os.path.join(s, 'redo.txt'))
assert lines[-1] == 'INDEX LIBRARY DONE 1 indexed, 0 failed' and level('Loose_1') == 'ok', lines

# when the scan after unpacking fails, the verdict from before it does not stay as if it covered the pack
second_scan_fails = True
lines = run('--redo', os.path.join(s, 'redo.txt'))
second_scan_fails = False
assert lines[-1] == 'INDEX LIBRARY DONE 1 indexed, 0 failed' and len(calls) == 3, (lines, calls)
assert not os.path.exists(os.path.join(index, 'Loose_1', 'safety.json')) and any('safety scan failed' in l for l in lines), lines
print('ok a failed scan after unpacking leaves no verdict')

# a scan that gave no verdict, or did not see the whole pack, keeps the editor out as well
out = os.path.join(s, 'verdicts')
os.makedirs(out)
assert index_library.unreal_refusal(out)
for verdict, refused in (({'level': 'ok', 'findings': [], 'complete': True}, False), ({'level': 'review', 'findings': [], 'complete': True}, False),
                         ({'level': 'review', 'findings': [], 'complete': False}, True), ({'level': 'danger', 'findings': [], 'complete': True}, True),
                         ({'level': 'ok', 'findings': []}, True), ({'findings': []}, True), ([], True)):
    with open(os.path.join(out, 'safety.json'), 'w') as f:
        json.dump(verdict, f)
    assert bool(index_library.unreal_refusal(out)) == refused, verdict
with open(os.path.join(out, 'safety.json'), 'w') as f:
    f.write('{broken')
assert index_library.unreal_refusal(out)
print('ok --unreal needs a finished scan with a verdict')

# a removed list that cannot be read stops the run before anything is scanned or indexed
make('Later_5/raw/model.obj')
make('removed.json', '{broken')
try:
    run()
    raise AssertionError('a broken removed list must stop the run')
except SystemExit as e:
    assert e.code not in (0, None) and calls == [] and library_lock.holder(packs) is None, (e.code, calls)
print('ok a removed list that cannot be read stops the run')

# the host project never gets a link to a Python folder (an init_unreal.py in it would run as the editor starts)
host, pack = os.path.join(s, 'unreal-host'), os.path.join(packs, 'Startup_3', 'unreal')
make('Startup_3/unreal/Content/python/init_unreal.py')
os.makedirs(os.path.join(host, 'Content'))
with contextlib.redirect_stdout(io.StringIO()):
    roots = index_pack.mount(host, pack)
assert roots == ['/Game/Meshes'] and os.listdir(os.path.join(host, 'Content')) == ['Meshes'], roots
print('ok a Python folder is not linked into the host project')
PY

# export_fbx.py --open, with a stand-in for Unreal's editor: only the asset's own packages are copied, into a project
# of its own (open-host, not the export host), the editor is started on it with the script that opens the asset,
# and while that window is open a second asset is refused instead of clearing the project under it
python3 -I - "$root/tools" "$s/open" <<'PY'
import json, os, subprocess, sys, time
tools, s = sys.argv[1], sys.argv[2]
sys.path.insert(0, tools)
import export_fbx
ed = export_fbx.editor(s + '/engine')
os.makedirs(os.path.dirname(ed))
open(ed, 'w').write('#!/bin/sh\nprintf "%s\\n" "$@" > "$(dirname "$1")/started"\nwhile [ ! -e "$(dirname "$1")/close" ]; do sleep 0.1; done\n')
os.chmod(ed, 0o755)
for rel in ('FX/NS_Fire.uasset', 'FX/M_Fire.uasset', 'Other/SM_Rock.uasset'):
    os.makedirs(os.path.dirname(f'{s}/pack/Content/{rel}'), exist_ok=True)
    open(f'{s}/pack/Content/{rel}', 'w').write('x')
json.dump({'pack': s + '/pack', 'asset': '/Game/FX/NS_Fire.NS_Fire', 'packages': ['/Game/FX/NS_Fire', '/Game/FX/M_Fire', '/Game/../Other/SM_Rock']},
          open(s + '/job.json', 'w'))
# no memory cap here: a CI runner has systemd-run but no user session
tool = [sys.executable, '-I', '-c', 'import sys; sys.path.insert(0, sys.argv.pop(1)); import export_fbx; export_fbx.capped = lambda memory, cmd: cmd; export_fbx.main()',
        tools, '--engine', s + '/engine', '--host', s + '/export-host', '--job', s + '/job.json', '--open']
first = subprocess.Popen(tool, stdout=subprocess.PIPE, text=True)
said = first.stdout.readline()
assert said.startswith('ASSETSHELF OPEN started'), said
host = s + '/open-host'
for _ in range(100):
    if os.path.exists(host + '/started'):
        break
    time.sleep(0.1)
args = open(host + '/started').read().split('\n')
assert args[0] == host + '/AssetShelfExport.uproject' and args[1] == f'-ExecCmds=py {host}/Saved/asset_shelf_open.py', args
assert "'/Game/FX/NS_Fire.NS_Fire'" in open(host + '/Saved/asset_shelf_open.py').read()
assert sorted(os.listdir(host + '/Content/FX')) == ['M_Fire.uasset', 'NS_Fire.uasset'] and os.listdir(host + '/Content') == ['FX']
assert not os.path.exists(s + '/export-host')
second = subprocess.run(tool, capture_output=True, text=True)
assert second.returncode == 1 and second.stdout.startswith('ASSETSHELF OPEN failed: ') and 'still open' in second.stdout, second
assert os.path.exists(host + '/Content/FX/NS_Fire.uasset')
open(host + '/close', 'w').close()
assert first.wait(10) == 0
with export_fbx.host_lock(host, wait=False):
    pass
print('ok export_fbx.py --open: a project of its own, only the asset\'s packages, one window at a time')
PY

# where there is no fcntl (Windows), index_pack.py and export_fbx.py must still load, and the host lock is taken
# and given back through msvcrt (a stand-in here: this only checks our side of it)
python3 -I - "$root/tools" "$s" <<'PY'
import subprocess, sys, types  # subprocess first: with a msvcrt in sight it would take this for Windows
tools, s = sys.argv[1], sys.argv[2]
sys.modules['fcntl'] = None  # "import fcntl" now fails as it does on Windows
calls = []
sys.modules['msvcrt'] = types.SimpleNamespace(LK_LOCK=1, LK_UNLCK=0, locking=lambda fd, mode, n: calls.append(mode))
sys.path.insert(0, tools)
import export_fbx, index_pack
assert index_pack.fcntl is None
with export_fbx.host_lock(s + '/windows-host'):
    assert calls == [1], calls
assert calls == [1, 0], calls
print('ok index_pack.py and export_fbx.py load without fcntl')
PY
echo "all passed"; rm -rf "${s:?}"
