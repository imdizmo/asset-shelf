#!/usr/bin/env bash
# index_library.py and index_pack.py on a made-up library, with no Unreal, Blender or ShelfIndex: the indexers are
# stand-ins, the safety scan and the library lock are the real ones. Checks that a run waits its turn (exit code 3
# while another job holds the library), that a stopped run stops its indexer before it gives the library back, that
# removed packs are left alone, that every pack is scanned before an indexer opens it and a raw pack again after its
# archives were unpacked, that --unreal refuses a pack rated "danger", that a Python folder is never linked into the
# host project, and that index_pack.py and export_fbx.py load where there is no fcntl (Windows).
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

# stopped in mid-run (SIGTERM): the indexer and what it started are stopped, and only then the lock is given back.
# The indexer is a real process here: a stand-in for index_raw.py that starts a child of its own (as Blender would
# be) and waits; the scan is the real one.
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
env -u SHELF_LOCK_PID python3 -I -c 'import sys
sys.path.insert(0, sys.argv[1])
import index_library
index_library.HERE = sys.argv[2] + "/stop/tools"
sys.argv = ["index_library.py", "--packs", sys.argv[2] + "/stop/packs", "--index", sys.argv[2] + "/stop/index", "--host", sys.argv[2] + "/host"]
index_library.main()' "$root/tools" "$s" >/dev/null &
pid=$!; indexer=""; child=""
trap 'kill $pid $indexer $child 2>/dev/null || true' EXIT  # whatever goes wrong below, nothing stays running
for _ in $(seq 100); do [[ -f "$s/stop/index/Loose_1/pids" ]] && break; sleep 0.1; done
[[ -f "$s/stop/index/Loose_1/pids" ]] || { kill "$pid" 2>/dev/null; fail "the indexer of a run did not start"; }
read -r indexer child < "$s/stop/index/Loose_1/pids"
[[ -f "$s/stop/packs/.shelf-lock" ]] && alive "$indexer" && alive "$child" || { kill "$pid" "$indexer" "$child" 2>/dev/null; fail "a run does not hold the lock while its indexer works"; }
kill -TERM "$pid"; code=0; wait "$pid" || code=$?
# the indexer itself is gone the moment the run ends; its child may take a moment to be collected
left=""; alive "$indexer" && left="the indexer"
for _ in $(seq 50); do alive "$child" || break; sleep 0.1; done
alive "$child" && left="$left what the indexer started"
[[ -z $left ]] || { kill "$indexer" "$child" 2>/dev/null; fail "stopped in mid-run: still running: $left"; }
[[ $code == 143 && ! -e "$s/stop/packs/.shelf-lock" ]] || fail "stopped in mid-run: exit code $code, lock left: $(ls -A "$s/stop/packs")"
ok "stopped in mid-run: stops its indexer, then gives the lock back"
trap - EXIT

python3 -I - "$root/tools" "$s" <<'PY'
import contextlib, io, json, os, subprocess, sys, zipfile
tools, s = sys.argv[1], sys.argv[2]
sys.path.insert(0, tools)
import index_library, index_pack, library_lock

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
    with open(os.path.join(index, pack, 'safety.json')) as f:
        return json.load(f)['level']

calls, before, second_scan_fails = [], {}, False
def stand_in(cmd, log, timeout):
    """The real safety scan; an indexer only writes an empty index, and notes that the library was held meanwhile.
    The one for raw packs unpacks their zips beside themselves first, as index_raw.py does."""
    tool = next(os.path.basename(c) for c in cmd if c.endswith(('.py', '.dll')) or 'ShelfIndex' in os.path.basename(c))
    pack = next(n for n in os.listdir(packs) if any(n in c.split(os.sep) for c in cmd))
    again = (tool, pack) in calls
    calls.append((tool, pack))
    assert (library_lock.holder(packs) or {}).get('what') == 'index', 'the library is not held during the run'
    if tool == 'safety_scan.py':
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
assert before['Zipped_6'] == 'ok' and level('Zipped_6') == 'danger' and level('Loose_1') == 'ok', before
print('ok a raw pack is scanned again after its archives were unpacked')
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

# when the scan after unpacking fails, the verdict from before it does not stay as if it covered the pack
with open(os.path.join(s, 'redo.txt'), 'w') as f:
    f.write('Loose_1\n')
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
