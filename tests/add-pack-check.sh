#!/usr/bin/env bash
# Adding your own folder or archive, the way the app does it: tools/add_pack.py copies a folder and an archive into a
# made-up library as packs, then just those are indexed and scanned (index_library.py --kind raw --redo/--order, as
# after a sync). The packs hold pictures only, so Blender is not needed. Also: links are left out, the inbox folder,
# and the library lock held by someone else.
set -euo pipefail
# a check is a plain command and then ok: in "test && ok" a failed test would not stop the script
trap 'echo "FAILED at line $LINENO: $BASH_COMMAND" >&2' ERR
root="$(cd "$(dirname "$0")/.." && pwd)"
command -v python3 >/dev/null || { echo "skipped: python3 is not installed"; exit 0; }
s="${HOME}/.cache/asset-shelf/scratch/add-pack-check"
rm -rf "${s:?}"; mkdir -p "$s/lib/packs" "$s/lib/index" "$s/src/Sign Kit/icons" "$s/elsewhere" "$s/host"
ok() { echo "ok $1"; }
add() { python3 -I "$root/tools/add_pack.py" --packs "$s/lib/packs" --index "$s/lib/index" --changed "$s/changed.txt" "$@"; }
index() { python3 -I "$root/tools/index_library.py" --kind raw --redo "$s/changed.txt" --order "$s/changed.txt" --limit "$(wc -l < "$s/changed.txt")" \
    --packs "$s/lib/packs" --index "$s/lib/index" --host "$s/host/host"; }
# a 1x1 PNG, a zip of two more, links that lead out of the folder, and an archive with a name too long to keep whole
# that holds a program
png=iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGD4DwABBAEAwS2OUAAAAABJRU5ErkJggg==
for f in arrow exit stairs; do echo "$png" | base64 -d > "$s/src/Sign Kit/icons/$f.png"; done
echo secret > "$s/elsewhere/secret.png"
ln -s "$s/elsewhere" "$s/src/Sign Kit/linked"; ln -s "$s/elsewhere/secret.png" "$s/src/Sign Kit/icons/linked.png"
long="$(printf 'W%.0s' {1..100})"
python3 -I - "$s/src/Tiles.zip" "$s/src/Sign Kit/icons/arrow.png" "$s/src/$long.zip" <<'PY'
import sys, zipfile
with zipfile.ZipFile(sys.argv[1], 'w') as z:
    z.write(sys.argv[2], 'tiles/floor.png'); z.write(sys.argv[2], 'tiles/wall.png')
with zipfile.ZipFile(sys.argv[3], 'w') as z:
    z.write(sys.argv[2], 'walls/brick.png'); z.writestr('tool/setup.exe', 'not a real program')
PY

add "$s/src/Sign Kit" "$s/src/Tiles.zip" "$s/src/$long.zip" > "$s/add.log"
[[ "$(cat "$s/changed.txt")" == $'added_Sign_Kit\nadded_Tiles\n'"added_${long:0:50}" ]]; ok "a folder and two archives become three packs"
[[ -f "$s/lib/packs/added_Sign_Kit/raw/other/Sign_Kit/icons/arrow.png" && -f "$s/lib/packs/added_Tiles/raw/other/Tiles.zip" ]]; ok "laid out as raw/<format>/<name>, the archive still an archive"
[[ -z "$(find "$s/lib/packs" -name 'linked*' -o -name 'secret*')" ]]; grep -q '2 links or special files left out' "$s/add.log"; ok "links are left out"
grep -q '"title": "Sign Kit"' "$s/lib/index/added_Sign_Kit/pack.json"; grep -q '"source": "added by hand"' "$s/lib/index/added_Tiles/pack.json"; ok "pack.json: the title and where it came from"
[[ -f "$s/src/Sign Kit/icons/arrow.png" && -f "$s/src/Tiles.zip" ]]; ok "the originals stay where they are"
[[ -f "$s/lib/packs/added_${long:0:50}/raw/other/${long:0:86}.zip" ]]; ok "an archive with a long name is cut short before its ending, not through it"

index > "$s/index.log"
grep -q 'INDEX LIBRARY DONE 3 indexed, 0 failed' "$s/index.log"; ok "just those three are indexed"
python3 -I - "$s/lib" "$long" <<'PY'
import json, os, sys
lib, long = sys.argv[1:]
for pack, path, level in (('added_Sign_Kit', 'other/Sign_Kit/icons', 'ok'), ('added_Tiles', 'other/Tiles/tiles', 'ok'),
                          ('added_' + long[:50], f'other/{long[:86]}/walls', 'danger')):
    assets = json.load(open(os.path.join(lib, 'index', pack, 'index.json')))['assets']
    assert [a['path'] for a in assets] == [path], assets
    assert json.load(open(os.path.join(lib, 'index', pack, 'safety.json')))['level'] == level, pack
PY
ok "their pictures are assets, the archives were unpacked by the indexer, and the scan found the program in the long-named one"

echo edited > "$s/lib/packs/added_Sign_Kit/raw/other/Sign_Kit/icons/arrow.png"
add "$s/src/Sign Kit" > /dev/null
[[ "$(cat "$s/changed.txt")" == added_Sign_Kit_2 && "$(cat "$s/lib/packs/added_Sign_Kit/raw/other/Sign_Kit/icons/arrow.png")" == edited ]]; ok "the same folder again is a second pack: nothing is written over"

mkdir -p "$s/lib/inbox/Door Pack"; cp "$s/src/Sign Kit/icons/exit.png" "$s/lib/inbox/Door Pack/"; cp "$s/src/Tiles.zip" "$s/lib/inbox/More Tiles.zip"; echo note > "$s/lib/inbox/readme.txt"
add --inbox > /dev/null
[[ "$(cat "$s/changed.txt")" == $'added_Door_Pack\nadded_More_Tiles' && "$(ls "$s/lib/inbox")" == $'added\nreadme.txt' && -f "$s/lib/inbox/added/Door Pack/exit.png" && -f "$s/lib/inbox/added/More Tiles.zip" ]]
ok "the inbox: each folder and archive is added, then moved to inbox/added"

# the lock: held by a process that is alive (this shell), nothing is added and the exit code is 3; a tool started by
# the holder passes and leaves the holder's lock alone
python3 -I -c 'import json, socket, sys, time; json.dump({"host": socket.gethostname(), "pid": int(sys.argv[2]), "what": "sync", "since": time.time()}, open(sys.argv[1], "w"))' "$s/lib/packs/.shelf-lock" $$
before="$(ls "$s/lib/packs")"; code=0
add "$s/src/Sign Kit" > "$s/busy.log" || code=$?
[[ $code == 3 && "$(ls "$s/lib/packs")" == "$before" ]]; grep -q 'the library is in use: sync' "$s/busy.log"; ok "a library someone else is writing to is left alone (exit code 3)"
SHELF_LOCK_PID=$$ add "$s/src/Sign Kit" > /dev/null
[[ "$(cat "$s/changed.txt")" == added_Sign_Kit_3 && -f "$s/lib/packs/.shelf-lock" ]]; ok "a run started by the holder goes ahead under the holder's lock"
echo "all passed"; rm -rf "${s:?}"
