#!/usr/bin/env bash
# index_library.py on a made-up library whose index files were cut short (a write that was stopped half-way) or are
# empty: those packs are indexed again, a pack with a whole index is left alone. The app lists such packs under
# "Not shown properly"; this is what lets File > Index new packs mend them. The indexers are stand-ins: no Unreal,
# Blender or ShelfIndex.
set -euo pipefail
command -v python3 >/dev/null || { echo "skipped: python3 is not installed"; exit 0; }
root="$(cd "$(dirname "$0")/.." && pwd)"
s="${SHELF_CHECK_SCRATCH:-${HOME}/.cache/asset-shelf/scratch}/index-cut-short-check"
rm -rf "${s:?}"; mkdir -p "$s"
trap 'rm -rf "${s:?}"' EXIT
env -u SHELF_LOCK_PID python3 -I - "$root/tools" "$s" <<'PY'
import contextlib, io, json, os, sys
tools, s = sys.argv[1], sys.argv[2]
sys.path.insert(0, tools)
import index_library

packs, index = os.path.join(s, 'packs'), os.path.join(s, 'index')
whole = json.dumps({'source': 'raw', 'assets': [{'path': 'a.obj', 'name': 'a', 'class': 'StaticMesh', 'tags': {}}] * 40}, indent=1)
for pack, text in (('Whole_1', whole), ('Spaces_2', whole + '\n' * 3), ('Cut_3', whole[:len(whole) // 2]), ('Empty_4', ''),
                   ('Tail_5', whole[:-1]), ('New_6', None)):
    os.makedirs(os.path.join(packs, pack, 'raw'))
    os.makedirs(os.path.join(index, pack))
    if text is not None:
        with open(os.path.join(index, pack, 'index.json'), 'w') as f:
            f.write(text)

assert not index_library.cut_short(os.path.join(index, 'Whole_1', 'index.json'))
assert index_library.cut_short(os.path.join(index, 'Cut_3', 'index.json'))
assert not index_library.cut_short(os.path.join(index, 'New_6', 'index.json')), 'a file that cannot be opened is left alone'
print('ok an index that was cut short is told from a whole one')

indexed, fails = [], True
def stand_in(cmd, log, timeout):
    """An indexer that fails the first time round, then writes a whole index; the safety scan does nothing."""
    if 'index_raw.py' not in ''.join(cmd):
        return True
    out = cmd[cmd.index('--out') + 1]
    indexed.append(os.path.basename(out))
    if not fails:
        with open(os.path.join(out, 'index.json'), 'w') as f:
            f.write(whole)
    return not fails
index_library.run = stand_in

def run():
    del indexed[:]
    sys.argv = ['index_library.py', '--packs', packs, '--index', index, '--host', os.path.join(s, 'host')]
    text = io.StringIO()
    with contextlib.redirect_stdout(text):
        index_library.main()
    return text.getvalue().splitlines()[-1]

redone = ['Cut_3', 'Empty_4', 'New_6', 'Tail_5']
last = run()
assert indexed == redone and last == 'INDEX LIBRARY DONE 0 indexed, 4 failed', (indexed, last)
print('ok a pack whose index was cut short is not taken for indexed, however the indexer ends')
fails = False
last = run()
assert indexed == redone and last == 'INDEX LIBRARY DONE 4 indexed, 0 failed', (indexed, last)
print('ok packs with a cut-short or empty index are indexed again, the whole ones are left alone')
last = run()
assert indexed == [] and last == 'INDEX LIBRARY DONE 0 indexed, 0 failed', (indexed, last)
print('ok once mended they are left alone')
PY
echo "all passed"
