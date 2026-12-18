#!/usr/bin/env bash
# The shelf command's check: a made-up library with one loose-file pack; search, show, pull (raw), the provenance
# line and licence copy, no overwriting, refusing a format the asset does not have, only models and pictures copied
# (never a script; a glTF's buffer and an OBJ's material list also from a folder under the model), nothing written
# through a link in the target folder (and a pull that is refused for one leaves the folder as it was), a pack with no
# safety scan (or one that cannot be read as a verdict, or that did not see all of the pack) refused unless forced,
# what such a scan did find still named, a scan command in that refusal that is safe to paste, and the scan's own
# result read as it is written.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
for p in dotnet python3 sha256sum; do
  command -v "$p" >/dev/null || { echo "shelf-check skipped: $p is not installed"; exit 0; }
done
s="${SCRATCH:-${HOME}/.cache/asset-shelf/scratch}/shelf-check"
rm -rf "${s:?}"; mkdir -p "$s/home/.config/asset-shelf" "$s/lib/index/Crates_abc123/provenance" "$s/lib/packs/Crates_abc123/raw/fbx/crates/textures" "$s/out"
cat > "$s/lib/index/Crates_abc123/index.json" <<'J'
{"source":"raw","assets":[{"path":"fbx/crates/crate_big.fbx","package":"fbx/crates/crate_big.fbx","name":"crate_big","class":"StaticMesh","tags":{"Triangles":"12"}}]}
J
echo '{"title":"Wooden Crates","licence":"CC0"}' > "$s/lib/index/Crates_abc123/pack.json"
echo '{"level":"ok","findings":[]}' > "$s/lib/index/Crates_abc123/safety.json"
echo "terms of the licence" > "$s/lib/index/Crates_abc123/provenance/licence-2026-11-18.txt"
sum=$(sha256sum "$s/lib/index/Crates_abc123/provenance/licence-2026-11-18.txt" | cut -c1-64)
cat > "$s/lib/index/Crates_abc123/provenance.json" <<J
{"version":1,"source":{"site":"Example","url":"https://example.com/crates","creator":"Someone"},"licence":{"name":"CC0","copies":[{"file":"provenance/licence-2026-11-18.txt","from":"test","saved":"2026-11-18","sha256":"$sum","kind":"licence"}],"credit":"Crates by Someone"},"acquired":{"how":"free download"},"receipts":[]}
J
crates="$s/lib/packs/Crates_abc123/raw/fbx/crates"
echo mesh > "$crates/crate_big.fbx"; echo tex > "$crates/textures/wood.png"
# what a hostile or just untidy pack holds beside its models: an editor script (Unity runs it on load), a program,
# a buffer and a material list with no model of theirs in the folder; and a glTF with its buffer, an OBJ with its list
mkdir -p "$crates/Editor" "$crates/gltf"
echo 'class X {}' > "$crates/Editor/X.cs"; echo run > "$crates/setup.sh"; echo data > "$crates/textures/blob.bin"; echo mat > "$crates/textures/lone.mtl"
echo '{}' > "$crates/gltf/crate.gltf"; echo buf > "$crates/gltf/crate.bin"; echo o > "$crates/gltf/crate.OBJ"; echo m > "$crates/gltf/crate.mtl"
# a glTF that names its buffer in a folder under its own, and an OBJ with its material list in one
mkdir -p "$crates/gltf/chair/buffers" "$crates/obj/materials"
echo '{"buffers":[{"uri":"buffers/scene.bin"}]}' > "$crates/gltf/chair/scene.gltf"; echo geometry > "$crates/gltf/chair/buffers/scene.bin"
echo o > "$crates/obj/bench.obj"; echo m > "$crates/obj/materials/bench.mtl"
echo "{\"Packs\":\"$s/lib/packs\",\"Index\":\"$s/lib/index\",\"Team\":\"\"}" > "$s/home/.config/asset-shelf/settings.json"
# no compile server or build node stays behind after the check
dotnet build "$root/cli/Shelf" -c Release -v q -nologo -p:UseSharedCompilation=false -nodeReuse:false >/dev/null
shelf() { HOME="$s/home" "$root/cli/Shelf/bin/Release/net10.0/shelf" "$@"; }
ok() { echo "ok $1"; }
bad() { echo "FAILED: $1 (files kept in $s)" >&2; exit 1; }
got="$s/out/Crates_abc123/fbx/crates"
id=$(shelf search wooden crate --json | python3 -I -c 'import json,sys; d=json.load(sys.stdin); assert len(d)==1, d; print(d[0]["id"])') && ok search || bad search
[[ $(shelf search nothinglikethis --json) == "[]" ]] && ok "search finds nothing" || bad "search finds nothing"
[[ $(shelf show "$id" --json) == *'"credit": "Crates by Someone"'*'"safety": "ok"'* ]] && ok show || bad show
said=$(shelf pull "$id" --to "$s/out" --format raw) || bad "pull"
[[ -f "$got/crate_big.fbx" && -f "$got/textures/wood.png" ]] && ok "pull copies the file and its textures" || bad "pull copies the file and its textures"
[[ ! -e "$got/Editor" && ! -e "$got/setup.sh" ]] && ok "pull leaves the editor script and the program in the library" || bad "pull copied a script: $(ls -R "$got")"
[[ -f "$got/gltf/crate.bin" && -f "$got/gltf/crate.mtl" && ! -e "$got/textures/blob.bin" && ! -e "$got/textures/lone.mtl" ]] && ok ".bin and .mtl only beside their model" || bad ".bin and .mtl only beside their model"
[[ $(cat "$got/gltf/chair/buffers/scene.bin" 2>/dev/null) == geometry && -f "$got/obj/materials/bench.mtl" ]] && ok "a glTF's buffer and an OBJ's material list in a folder under their model come along" || bad "a buffer in a subfolder was left out: the model has no geometry ($said)"
[[ $said == *"left out: 4 files"*"Editor/X.cs"* ]] && ok "pull says what it left out" || bad "pull says what it left out: $said"
grep -q '"name":"crate_big"' "$s/out/AssetShelf.provenance.jsonl" && ok "provenance line" || bad "provenance line"
grep -q "terms of the licence" "$s/out/licences/Crates_abc123.txt" && ok "licence copy" || bad "licence copy"
echo mine > "$got/crate_big.fbx"; shelf pull "$id" --to "$s/out" --format raw >/dev/null
[[ $(cat "$got/crate_big.fbx") == mine ]] && ok "never overwrites" || bad "never overwrites"
! shelf pull "$id" --to "$s/out" --format unreal 2>/dev/null && ok "refuses a format the asset lacks" || bad "refuses a format the asset lacks"
[[ $(SHELF_MEANING= PATH=/usr/bin:/bin shelf search --meaning "a crate" 2>&1 || true) == *"is an add-on"* ]] && ok "meaning search says it is an add-on when absent" || bad "meaning search says it is an add-on when absent"
# a link inside the pack is not followed out of it, and a licence copy that changed since it was recorded is not copied
ln -s /etc "$crates/textures/etc"; echo changed >> "$s/lib/index/Crates_abc123/provenance/licence-2026-11-18.txt"
shelf pull "$id" --to "$s/out2" --format raw >/dev/null
[[ -f "$s/out2/Crates_abc123/fbx/crates/crate_big.fbx" && ! -e "$s/out2/Crates_abc123/fbx/crates/textures/etc" ]] && ok "links are not followed" || bad "links are not followed"
[[ ! -e "$s/out2/licences/Crates_abc123.txt" ]] && ok "a changed licence copy is not copied" || bad "a changed licence copy is not copied"
# the target is a project other things wrote into: a link in it is never written through. A linked folder on the way
# to a file, or a link where the file itself goes (to something that is not there yet), stops the pull
there=Crates_abc123/fbx/crates
mkdir -p "$s/elsewhere" "$s/out6/$there"; ln -s "$s/elsewhere" "$s/out6/$there/textures"
holds() { (cd "$1" && find . | LC_ALL=C sort); }
was=$(holds "$s/out6")
said=$(shelf pull "$id" --to "$s/out6" --format raw 2>&1) && bad "pulled through a linked folder: $said" || true
[[ -z $(ls -A "$s/elsewhere") && $said == *"is a link"* ]] && ok "a linked folder in the target is not written through" || bad "a linked folder in the target: $said / $(ls -A "$s/elsewhere")"
# the link is seen before the first file is copied: a pull stopped at it half-way would leave models in the project
# with no line in its list of pulls
[[ $(holds "$s/out6") == "$was" ]] && ok "a pull refused for a link leaves the target as it was" || bad "a refused pull left files behind: $(holds "$s/out6")"
# the same for a link where the licence text goes: seen first, not after the files and the line in the list (which a
# second try would then add once more)
echo "terms of the licence" > "$s/lib/index/Crates_abc123/provenance/licence-2026-11-18.txt"  # as recorded again: it is copied
mkdir -p "$s/out11"; ln -s "$s/elsewhere" "$s/out11/licences"; was=$(holds "$s/out11")
for try in 1 2; do
  said=$(shelf pull "$id" --to "$s/out11" --format raw 2>&1) && bad "pulled beside a linked licences folder: $said" || true
  [[ $said == *"is a link"* && $(holds "$s/out11") == "$was" && -z $(ls -A "$s/elsewhere") ]] || bad "a linked licences folder, try $try: $said / $(holds "$s/out11")"
done
ok "a link where the licence text goes refuses the pull before anything is copied or listed, every time"
mkdir -p "$s/out12/licences"; ln -s "$s/victim5" "$s/out12/licences/Crates_abc123.txt"; was=$(holds "$s/out12")
said=$(shelf pull "$id" --to "$s/out12" --format raw 2>&1) && bad "pulled over a linked licence text: $said" || true
[[ $said == *"is a link"* && $(holds "$s/out12") == "$was" && ! -e "$s/victim5" ]] && ok "so does a link under the licence text's own name" || bad "a linked licence text: $said / $(holds "$s/out12")"
mkdir -p "$s/out7/$there/textures"; ln -s "$s/victim" "$s/out7/$there/textures/wood.png"; was=$(holds "$s/out7")
said=$(shelf pull "$id" --to "$s/out7" --format raw 2>&1) && bad "pulled over a link: $said" || true
[[ ! -e "$s/victim" && -L "$s/out7/$there/textures/wood.png" && $said == *"is a link"* && $(holds "$s/out7") == "$was" ]] && ok "a link where a file goes is not written through, and nothing else is copied" || bad "a link where a file goes: $said / $(holds "$s/out7")"
mkdir -p "$s/out10"; ln -s "$s/victim4" "$s/out10/AssetShelf.provenance.jsonl"
said=$(shelf pull "$id" --to "$s/out10" --format raw 2>&1) && bad "pulled beside a linked list of pulls: $said" || true
[[ ! -e "$s/victim4" && ! -e "$s/out10/Crates_abc123" && $said == *"is a link"* ]] && ok "the list of pulls is not written through a link, and nothing is copied" || bad "a linked list of pulls: $said"
# the copy's temporary file is made new under a name of its own: a link lying under the name it once had
# ("<file>.part") is not written through, and nothing temporary is left
mkdir -p "$s/out8/$there"; echo keep > "$s/victim2"; ln -s "$s/victim2" "$s/out8/$there/crate_big.fbx.part"
shelf pull "$id" --to "$s/out8" --format raw >/dev/null || bad "pull beside a link named like a temporary file"
[[ $(cat "$s/victim2") == keep && $(cat "$s/out8/$there/crate_big.fbx") == mesh && ! -L "$s/out8/$there/crate_big.fbx" && -L "$s/out8/$there/crate_big.fbx.part" ]] \
  && ok "the copy's temporary file is never an existing link" || bad "the copy wrote through a link: victim2 holds $(cat "$s/victim2")"
[[ -z $(find "$s/out8" -name '*.part' ! -type l) ]] && ok "no temporary file is left" || bad "temporary files left: $(find "$s/out8" -name '*.part')"
# what a pull that was stopped half-way left is taken away by the next pull of that file, and only that
echo half > "$s/out8/$there/textures/wood.png.abcdefgh.ijk.part"; echo mine > "$s/out8/$there/textures/notes.part"; rm "$s/out8/$there/textures/wood.png"
shelf pull "$id" --to "$s/out8" --format raw >/dev/null || bad "pull after a stopped one"
[[ $(cat "$s/out8/$there/textures/wood.png") == tex && ! -e "$s/out8/$there/textures/wood.png.abcdefgh.ijk.part" && $(cat "$s/out8/$there/textures/notes.part") == mine ]] \
  && ok "the next pull takes away what a stopped one left, and nothing else" || bad "after a stopped pull: $(ls "$s/out8/$there/textures")"
# a pack whose scan found something that runs by itself is refused; so is one that was never scanned (no verdict is
# not a clean one), with the way to scan it; --force pulls either, still without the script
echo '{"level":"danger","findings":[{"level":"danger","rule":"Program","path":"raw/fbx/crates/setup.sh","detail":""}]}' > "$s/lib/index/Crates_abc123/safety.json"
said=$(shelf pull "$id" --to "$s/out3" --format raw 2>&1) && bad "pulled from a pack that runs code" || true
[[ ! -e "$s/out3/Crates_abc123" && $said == *"can run code (Program: raw/fbx/crates/setup.sh)"* && $said != *"could not read all"* ]] && ok "refuses a pack that runs code, and names the file" || bad "refuses a pack that runs code: $said"
rm "$s/lib/index/Crates_abc123/safety.json"
[[ $(shelf show "$id" --json) == *'"safety": "not scanned"'* ]] && ok "show says not scanned" || bad "show says not scanned"
said=$(shelf pull "$id" --to "$s/out3" --format raw 2>&1) && bad "pulled from a pack that was never scanned" || true
[[ ! -e "$s/out3/Crates_abc123" && $said == *"never checked"*"safety_scan.py"*"--force"* ]] && ok "refuses a pack that was never scanned, and says how to scan it" || bad "refuses a pack that was never scanned: $said"
shelf pull "$id" --to "$s/out3" --format raw --force >/dev/null
[[ -f "$s/out3/Crates_abc123/fbx/crates/crate_big.fbx" && ! -e "$s/out3/Crates_abc123/fbx/crates/Editor" ]] && ok "--force pulls it, without the script" || bad "--force pulls it, without the script"
# a scan result that is not a verdict the scan writes (no level, a word it never uses, another shape) is no verdict
for broken in '{"level":null,"findings":[]}' '{"level":"OK","findings":[]}' '[]' '{"level":"ok","findings":{}}'; do
  echo "$broken" > "$s/lib/index/Crates_abc123/safety.json"
  [[ $(shelf show "$id" --json) == *'"safety": "not scanned"'* ]] || bad "show reads $broken as a verdict"
  said=$(shelf pull "$id" --to "$s/out4" --format raw 2>&1) && bad "pulled with the scan result $broken" || true
  [[ ! -e "$s/out4/Crates_abc123" && $said == *"never checked"* ]] || bad "scan result $broken: $said"
done
ok "a scan result that is no verdict is refused like no scan"
# a scan that could not see all of the pack, a result marked as not final and one with a mark this version does not
# know are no verdict either: show says incomplete (after what the scan did find to look at), and the refusal says to
# scan again
for half in '{"level":"review","complete":false,"findings":[{"level":"review","rule":"Folder that could not be read","path":"raw/fbx","detail":""}]}' \
            '{"level":"ok","complete":false,"findings":[]}' '{"level":"ok","complete":null,"findings":[]}' '{"level":"ok","complete":"yes","findings":[]}' \
            '{"level":"ok","complete":true,"provisional":true,"findings":[]}' '{"level":"ok","complete":true,"stage":"before unpacking","findings":[]}'; do
  echo "$half" > "$s/lib/index/Crates_abc123/safety.json"
  [[ $half == *'"level":"review"'* ]] && word="review (incomplete)" || word="incomplete"
  [[ $(shelf show "$id" --json) == *"\"safety\": \"$word\""* ]] || bad "show does not say $word for $half"
  said=$(shelf pull "$id" --to "$s/out4" --format raw 2>&1) && bad "pulled with the scan result $half" || true
  [[ ! -e "$s/out4/Crates_abc123" && $said == *"not checked for code all the way"*"safety_scan.py"*"--force"* ]] || bad "scan result $half: $said"
done
ok "a scan that did not see all of the pack is refused, and show says incomplete"
# but what such a scan did find is not lost with its verdict: the scan's own result for a pack with a program beside a
# folder it could not read (danger, complete: false) still reads as danger, and the refusal names the program instead
# of saying to scan again, which would change nothing
for half in '"complete":false' '"complete":true,"provisional":true'; do
  echo '{"level":"danger",'"$half"',"findings":[{"level":"danger","rule":"Executable or library","path":"raw/fbx/crates/setup.exe","detail":""},{"level":"review","rule":"Folder that could not be read (not inspected)","path":"raw/fbx/crates/locked","detail":"PermissionError"}]}' > "$s/lib/index/Crates_abc123/safety.json"
  [[ $(shelf show "$id" --json) == *'"safety": "danger (incomplete)"'* ]] || bad "show hides the danger an unfinished scan found ($half): $(shelf show "$id" --json | grep safety)"
  said=$(shelf pull "$id" --to "$s/out4" --format raw 2>&1) && bad "pulled from a pack whose unfinished scan found a program ($half)" || true
  [[ ! -e "$s/out4/Crates_abc123" && $said == *"can run code (Executable or library: raw/fbx/crates/setup.exe)"*"could not read all of the pack"*"--force"* && $said != *"Check it with"* ]] || bad "an unfinished scan that found a program ($half): $said"
done
ok "a program found by a scan that did not see all of the pack: show says danger (incomplete), and the refusal names it"
for whole in '{"level":"ok","complete":true,"findings":[]}' '{"level":"ok","complete":true,"provisional":false,"findings":[]}' '{"level":"ok","findings":[]}'; do
  echo "$whole" > "$s/lib/index/Crates_abc123/safety.json"
  [[ $(shelf show "$id" --json) == *'"safety": "ok"'* ]] || bad "show does not read $whole as ok"
done
ok "a finished scan result stands, and so does one from before the scan said whether it saw everything"
rm "$s/lib/index/Crates_abc123/safety.json"
# the command the refusal prints is there to be pasted: run as printed it scans the pack (which holds a program, so
# the verdict is danger). Only when this checkout's path is plain; otherwise no command is printed, as checked below.
if [[ $root$s =~ ^[A-Za-z0-9/._-]+$ ]]; then
  said=$(shelf pull "$id" --to "$s/out4" --format raw 2>&1 || true)
  cmd=${said#*Check it with: }; cmd=${cmd%; --force*}
  (cd "$s" && bash -c "$cmd" >/dev/null) || bad "the printed scan command does not run: $cmd"
  [[ $(shelf show "$id" --json) == *'"safety": "danger"'* ]] && ok "the printed scan command scans the pack" || bad "the printed scan command left no verdict: $cmd"
fi
# a pack folder named to run something when its path is pasted into a shell: the refusal prints no command for it
evil='Evil"$(touch PWNED)`touch PWNED`'"'"
mkdir -p "$s/lib/index/$evil" "$s/lib/packs/$evil/raw/fbx"; echo mesh > "$s/lib/packs/$evil/raw/fbx/trap.fbx"
echo '{"source":"raw","assets":[{"path":"fbx/trap.fbx","package":"fbx/trap.fbx","name":"trapdoor","class":"StaticMesh","tags":{}}]}' > "$s/lib/index/$evil/index.json"
echo '{"title":"Trap Door"}' > "$s/lib/index/$evil/pack.json"
trap_id=$(shelf search trapdoor --json | python3 -I -c 'import json,sys; d=json.load(sys.stdin); assert len(d)==1, d; print(d[0]["id"])') || bad "search finds the oddly named pack"
said=$(shelf pull "$trap_id" --to "$s/out5" --format raw 2>&1) && bad "pulled from the oddly named pack, never scanned" || true
[[ $said == *"never checked"*"safety_scan.py"*"--force"* && $said != *'$('* && $said != *'`'* && $said != *PWNED* ]] && ok "no command to paste for a folder name a shell would act on" || bad "the refusal carries the folder name: $said"
# what the scan writes and what shelf reads must agree: the scan's own result for a pack with nothing but a model in
# it is a verdict, ok, and the model is pulled without --force
mkdir -p "$s/lib/index/Planks_xyz789" "$s/lib/packs/Planks_xyz789/raw/fbx"; echo mesh > "$s/lib/packs/Planks_xyz789/raw/fbx/plank.fbx"
echo '{"source":"raw","assets":[{"path":"fbx/plank.fbx","package":"fbx/plank.fbx","name":"plank","class":"StaticMesh","tags":{}}]}' > "$s/lib/index/Planks_xyz789/index.json"
echo '{"title":"Pine Planks"}' > "$s/lib/index/Planks_xyz789/pack.json"
python3 -I "$root/tools/safety_scan.py" "$s/lib/packs/Planks_xyz789" "$s/lib/index/Planks_xyz789" >/dev/null || bad "the scan of a clean pack failed"
[[ $(shelf show Planks_xyz789 --json) == *'"safety": "ok"'* ]] && shelf pull Planks_xyz789/fbx/plank.fbx --to "$s/out9" --format raw >/dev/null && [[ -f "$s/out9/Planks_xyz789/fbx/plank.fbx" ]] \
  && ok "the scan's own result for a clean pack is read as ok" || bad "the scan's own result is not read as a verdict: $(cat "$s/lib/index/Planks_xyz789/safety.json")"
# the same for a pull into an Unreal project's Content (it copies as Send to Unreal does, through "<file>.part"): a
# link under that name, or a linked folder on the way, stops the pull before anything is copied
mkdir -p "$s/lib/index/Walls_uvw456" "$s/lib/packs/Walls_uvw456/unreal/Content/Walls"; echo package > "$s/lib/packs/Walls_uvw456/unreal/Content/Walls/SM_Wall.uasset"
echo '{"assets":[{"path":"/Game/Walls/SM_Wall","package":"/Game/Walls/SM_Wall","name":"SM_Wall","class":"StaticMesh","tags":{}}]}' > "$s/lib/index/Walls_uvw456/index.json"
echo '{"title":"Stone Walls"}' > "$s/lib/index/Walls_uvw456/pack.json"; echo '{"level":"ok","findings":[],"complete":true}' > "$s/lib/index/Walls_uvw456/safety.json"
wall=$(shelf search SM_Wall --json | python3 -I -c 'import json,sys; d=json.load(sys.stdin); assert len(d)==1, d; print(d[0]["id"])') || bad "search finds the Unreal asset"
for game in game1 game2 game3; do mkdir -p "$s/$game/Content"; echo '{}' > "$s/$game/Game.uproject"; done
mkdir -p "$s/game1/Content/Walls"; echo keep > "$s/victim3"; ln -s "$s/victim3" "$s/game1/Content/Walls/SM_Wall.uasset.part"
said=$(shelf pull "$wall" --to "$s/game1" --format unreal 2>&1) && bad "pulled into Content through a link: $said" || true
[[ $(cat "$s/victim3") == keep && ! -e "$s/game1/Content/Walls/SM_Wall.uasset" && $said == *"is a link"* ]] && ok "unreal: a link under the temporary file's name is not written through" || bad "unreal: wrote through a link: $said / $(cat "$s/victim3")"
mkdir -p "$s/elsewhere2"; ln -s "$s/elsewhere2" "$s/game2/Content/Walls"
said=$(shelf pull "$wall" --to "$s/game2" --format unreal 2>&1) && bad "pulled into Content through a linked folder: $said" || true
[[ -z $(ls -A "$s/elsewhere2") && $said == *"is a link"* ]] && ok "unreal: a linked folder in Content is not written through" || bad "unreal: a linked folder in Content: $said"
shelf pull "$wall" --to "$s/game3" --format unreal >/dev/null && [[ $(cat "$s/game3/Content/Walls/SM_Wall.uasset") == package ]] && ok "unreal: a plain project gets the package" || bad "unreal: a plain project gets the package"
echo "all passed"; rm -rf "${s:?}"
