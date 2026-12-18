#!/usr/bin/env bash
# The shelf command's check: a made-up library with one loose-file pack; search, show, pull (raw), the provenance
# line and licence copy, no overwriting, refusing a format the asset does not have, only models and pictures copied
# (never a script), a pack with no safety scan (or one that cannot be read as a verdict) refused unless forced, and
# a scan command in that refusal that is safe to paste.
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
# a pack whose scan found something that runs by itself is refused; so is one that was never scanned (no verdict is
# not a clean one), with the way to scan it; --force pulls either, still without the script
echo '{"level":"danger","findings":[{"level":"danger","rule":"Program","path":"raw/fbx/crates/setup.sh","detail":""}]}' > "$s/lib/index/Crates_abc123/safety.json"
! shelf pull "$id" --to "$s/out3" --format raw 2>/dev/null && [[ ! -e "$s/out3/Crates_abc123" ]] && ok "refuses a pack that runs code" || bad "refuses a pack that runs code"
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
echo "all passed"; rm -rf "${s:?}"
