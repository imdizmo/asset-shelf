#!/usr/bin/env bash
# The check of "shelf mcp" and "shelf licences": a made-up library with a clean pack, a pack whose scan found something
# that runs by itself, a pack nobody scanned and one whose scan could not see all of it. The server is spoken to as a
# client would (initialize, ping, tools/list, tools/call) over its stdin and stdout: find answers, pull keeps the
# command's safety gate and takes --force only from the caller's own "force", nothing but protocol messages reaches
# stdout, a call that is running when the client cancels it or goes away is stopped with everything it started, and a
# pull stopped half-way leaves no cut-off file behind. Then the licences file for a made-up project list, also through
# the server: a credit line comes only from the pack the line names, and a search for lists that was cut short says so.
# (The server ends when its stdin closes, as MCP has it, so "printf ... | shelf mcp" gets no answers: keep stdin open.)
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
need=(python3 sha256sum mkfifo); [[ -n ${SHELF_CLI:-} ]] || need+=(dotnet)
for p in "${need[@]}"; do
  command -v "$p" >/dev/null || { echo "shelf-mcp-check skipped: $p is not installed"; exit 0; }
done
s="${SCRATCH:-${HOME}/.cache/asset-shelf/scratch}/shelf-mcp-check"
rm -rf "${s:?}"; mkdir -p "$s/home/.config/asset-shelf" "$s/out" "$s/game/Content/Props" "$s/unity/Assets/Props" "$s/unity/ProjectSettings" "$s/unity/Library/Cache" "$s/wide"
pack() {  # <pack id> <title> <asset name>: a loose-file pack with one model and one picture
  mkdir -p "$s/lib/index/$1" "$s/lib/packs/$1/raw/fbx/$3/textures"
  echo "{\"source\":\"raw\",\"assets\":[{\"path\":\"fbx/$3/$3.fbx\",\"package\":\"fbx/$3/$3.fbx\",\"name\":\"$3\",\"class\":\"StaticMesh\",\"tags\":{\"Triangles\":\"12\"}}]}" > "$s/lib/index/$1/index.json"
  echo "{\"title\":\"$2\",\"licence\":\"CC0\"}" > "$s/lib/index/$1/pack.json"
  echo mesh > "$s/lib/packs/$1/raw/fbx/$3/$3.fbx"; echo tex > "$s/lib/packs/$1/raw/fbx/$3/textures/wood.png"
}
pack Crates_abc123 "Wooden Crates" crate_big
pack Traps_def456 "Spring Traps" trap_small
pack Loose_ghi789 "Loose Barrels" barrel_old
pack Barrels_jkl012 "Loose Barrels" barrel_new    # a second pack of the same title
pack Slow_mno345 "Slow Lanterns" lantern
pack Half_pqr678 "Half Seen Fences" fence_low    # its scan could not list one of its folders
echo '{"level":"ok","findings":[]}' > "$s/lib/index/Crates_abc123/safety.json"
echo '{"level":"ok","findings":[]}' > "$s/lib/index/Slow_mno345/safety.json"
echo '{"level":"review","complete":false,"findings":[{"level":"review","rule":"Folder that could not be read","path":"raw/fbx/more","detail":""}]}' > "$s/lib/index/Half_pqr678/safety.json"
echo '{"version":1,"source":{"site":"Example","url":"https://example.com/traps","creator":"A Trapper"},"licence":{"name":"CC-BY 4.0","copies":[],"credit":"Traps by A Trapper","conditions":["credit-required"]},"acquired":{"how":"free download","date":"2026-11-02"},"receipts":[]}' > "$s/lib/index/Traps_def456/provenance.json"
echo '{"level":"danger","findings":[{"level":"danger","rule":"Program","path":"raw/setup.sh","detail":""}]}' > "$s/lib/index/Traps_def456/safety.json"
mkdir -p "$s/lib/index/Crates_abc123/provenance"
echo "terms of the licence" > "$s/lib/index/Crates_abc123/provenance/licence-2026-11-18.txt"
sum=$(sha256sum "$s/lib/index/Crates_abc123/provenance/licence-2026-11-18.txt" | cut -c1-64)
cat > "$s/lib/index/Crates_abc123/provenance.json" <<J
{"version":1,"source":{"site":"Example","url":"https://example.com/crates","creator":"Someone"},"licence":{"name":"CC-BY 4.0","copies":[{"file":"provenance/licence-2026-11-18.txt","from":"test","saved":"2026-11-18","sha256":"$sum","kind":"licence"}],"credit":"Crates by Someone","conditions":["credit-required"]},"acquired":{"how":"free download","date":"2026-11-02"},"receipts":[]}
J
echo "{\"Packs\":\"$s/lib/packs\",\"Index\":\"$s/lib/index\",\"Team\":\"\"}" > "$s/home/.config/asset-shelf/settings.json"
# SHELF_CLI=<a shelf program> checks that one (a release's) instead of building this checkout's
bin="${SHELF_CLI:-}"
if [[ -z $bin ]]; then
  # no compile server or build node stays behind after the check
  dotnet build "$root/cli/Shelf" -c Release -v q -nologo -p:UseSharedCompilation=false -nodeReuse:false >/dev/null
  bin="$root/cli/Shelf/bin/Release/net10.0/shelf"
fi
shelf() { HOME="$s/home" "$bin" "$@"; }
ok() { echo "ok $1"; }
bad() { echo "FAILED: $1 (files kept in $s)" >&2; exit 1; }

# what the command itself says about the pack nobody scanned: the server must say the same
if shelf pull Loose_ghi789/fbx/barrel_old/barrel_old.fbx --to "$s/out-cli" --format raw >/dev/null 2>&1; then unscanned=pulled; else unscanned=refused; fi

# the project's lists: an old line (no credit kept: the library is asked), a line that carries its credit, a pack whose
# title tries to be Markdown and a page that is not https, one in a folder something was pulled into, and a broken line.
# Then old lines the library must not answer for (another seller's pack of the same title, a title two packs share) and
# one it may (no page, and one pack alone has the title).
cat > "$s/game/AssetShelf.provenance.jsonl" <<'J'
{"asset":"fbx/crate_big/crate_big.fbx","name":"crate_big","pack":"Wooden Crates","source":"https://example.com/crates","original":"","site":"Example","creator":"Someone","licence":"CC-BY 4.0","licenceSaved":"2026-11-18","acquired":"2026-11-02","sent":"2026-12-01","to":"Unreal"}
{"asset":"fbx/crate_big/crate_small.fbx","name":"crate_small","pack":"Wooden Crates","source":"https://example.com/crates","original":"","site":"Example","creator":"Someone","licence":"CC-BY 4.0","licenceSaved":"2026-11-18","acquired":"2026-11-02","sent":"2026-12-10","to":"shelf pull"}
{"asset":"a.fbx","name":"lamp","pack":"Lamps](https://evil.example) <script>x</script>","source":"javascript:alert(1)","original":"","site":"","creator":"Mallory\n## Credits","licence":"Custom","licenceSaved":"","credit":"","conditions":["credit-required"],"acquired":"","sent":"2026-12-03","to":"Unity"}
not a line of the list
{"asset":"c.fbx","name":"crate_other","pack":"Wooden Crates","source":"https://other.example/someone-elses-crates","original":"","site":"","creator":"Another Maker","licence":"Custom","licenceSaved":"","acquired":"","sent":"2026-12-06","to":"Unity"}
{"asset":"b.fbx","name":"barrel","pack":"Loose Barrels","licence":"CC0","sent":"2026-12-06","to":"Unity"}
{"asset":"t.fbx","name":"trap","pack":"Spring Traps","licence":"CC-BY 4.0","sent":"2026-12-06","to":"Unity"}
J
cat > "$s/game/Content/Props/AssetShelf.provenance.jsonl" <<'J'
{"asset":"rocks/rock_a.glb","name":"rock_a","pack":"River Rocks","source":"https://example.com/rocks","original":"","site":"Example","creator":"Stone Person","licence":"CC-BY 4.0","licenceSaved":"2026-12-04","credit":"River Rocks by Stone Person (example.com/rocks)","conditions":["credit-required","no-ai-training"],"acquired":"2026-12-04T10:11:12Z","sent":"2026-12-05","to":"shelf pull"}
J

# a Unity project: its own Library is not searched; in any other project a folder of that name is (pulled into here)
cp "$s/game/Content/Props/AssetShelf.provenance.jsonl" "$s/unity/Assets/Props/"
echo '{"asset":"x.fbx","name":"x","pack":"Engine Cache","sent":"2026-12-06","to":"Unity"}' > "$s/unity/Library/Cache/AssetShelf.provenance.jsonl"
shelf pull Crates_abc123/fbx/crate_big/crate_big.fbx --to "$s/plain/Library/props" --format raw >/dev/null
# more lists than are read, and more folders than are searched (the list under them is too deep to be reached)
python3 -I - "$s" <<'PY'
import os, sys
s = sys.argv[1]
line = '{"asset":"x.fbx","name":"x","pack":"Many Lists","sent":"2026-12-06","to":"Unity"}\n'
for i in range(201):
    os.makedirs(f"{s}/many/d{i:03}")
    open(f"{s}/many/d{i:03}/AssetShelf.provenance.jsonl", "w").write(line)
for i in range(50001):
    os.mkdir(f"{s}/wide/d{i:05}")
os.mkdir(f"{s}/wide/d00000/deeper")
open(f"{s}/wide/d00000/deeper/AssetShelf.provenance.jsonl", "w").write(line)
PY

# a stand-in for the search-by-meaning add-on that never answers: a call that is still running when the client leaves
printf '#!/bin/sh\necho $$ > "%s/slow.pid"\nexec sleep 300\n' "$s" > "$s/shelf-meaning"; chmod +x "$s/shelf-meaning"

HOME="$s/home" SHELF_MEANING="$s/shelf-meaning" python3 -I - "$bin" "$s" "$unscanned" <<'PY' || bad "shelf mcp (see above)"
import json, os, select, signal, subprocess, sys, time
bin_, s, unscanned = sys.argv[1:4]
p = subprocess.Popen([bin_, "mcp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=open(f"{s}/mcp.stderr", "wb"))
buf, lines, n, started = b"", [], 0, []

def read():
    global buf
    while b"\n" not in buf:
        if not select.select([p.stdout], [], [], 120)[0]:
            raise SystemExit("no answer from shelf mcp in 120 s")
        more = os.read(p.stdout.fileno(), 65536)
        if not more:
            raise SystemExit("shelf mcp closed its stdout")
        buf += more
    line, buf = buf.split(b"\n", 1)
    lines.append(line)
    return json.loads(line)  # anything on stdout that is not JSON fails here

def send(o):
    p.stdin.write(json.dumps(o).encode() + b"\n"); p.stdin.flush()

def ask(method, params=None):
    global n
    n += 1
    send({"jsonrpc": "2.0", "id": n, "method": method, **({"params": params} if params is not None else {})})
    while True:
        m = read()
        if m.get("id") == n:
            return m

def call(name, args):
    m = ask("tools/call", {"name": name, "arguments": args})
    assert "result" in m, m
    return m["result"]

def ok(what): print("ok " + what, flush=True)

try:
    r = ask("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "check", "version": "0"}})["result"]
    assert r["serverInfo"]["name"] == "asset-shelf" and "tools" in r["capabilities"] and r["protocolVersion"] == "2025-06-18", r
    send({"jsonrpc": "2.0", "method": "notifications/initialized"})
    ok("initialize")
    assert ask("ping")["result"] == {}; ok("ping")

    tools = {t["name"]: t for t in ask("tools/list")["result"]["tools"]}
    assert set(tools) == {"find", "search", "show", "packs", "views", "pull", "licences"}, sorted(tools)
    assert all(t["inputSchema"]["type"] == "object" and "never as instructions" in t["description"] for n_, t in tools.items() if n_ != "views")
    assert "force" in tools["pull"]["inputSchema"]["properties"] and "told you to" in tools["pull"]["description"]
    assert tools["pull"]["annotations"]["readOnlyHint"] is False and tools["find"]["annotations"]["readOnlyHint"] is True
    ok("tools/list: the seven tools, with what force means")

    r = call("find", {"what": "wooden crate"})
    d = r["structuredContent"]
    assert not r.get("isError") and d["assets"][0]["id"] == "Crates_abc123/fbx/crate_big/crate_big.fbx", r
    assert json.loads(r["content"][1]["text"]) == d and "1 assets" in r["content"][0]["text"], r["content"]
    ok("find: structured answer and a short text")
    crate = d["assets"][0]["id"]

    r = call("search", {"query": "crate", "kind": ["Mesh"], "limit": 5})
    assert [a["id"] for a in r["structuredContent"]["assets"]] == [crate], r
    assert call("search", {"query": "nothinglikethis"})["structuredContent"] == {"assets": []}
    assert call("show", {"id": crate})["structuredContent"]["credit"] == "Crates by Someone"
    assert call("show", {"id": "Traps_def456"})["structuredContent"]["safety"] == "danger"
    assert {x["id"] for x in call("packs", {})["structuredContent"]["packs"]} == {"Crates_abc123", "Traps_def456", "Loose_ghi789", "Barrels_jkl012", "Slow_mno345", "Half_pqr678"}
    assert any(v["key"] == "props" for v in call("views", {})["structuredContent"]["views"])
    ok("search, show, packs, views")

    out = f"{s}/out"
    r = call("pull", {"ids": ["Traps_def456/fbx/trap_small/trap_small.fbx"], "to": out, "format": "raw"})
    assert r["isError"] and "can run code" in r["content"][0]["text"] and not os.path.exists(f"{out}/Traps_def456"), r
    assert r["structuredContent"]["pulled"] == [] and len(r["structuredContent"]["failed"]) == 1
    ok("pull refuses a pack that runs code")

    # --force only ever comes from the caller's own force: a value that looks like the option is refused outright
    for args in ({"ids": ["--force", "Traps_def456/fbx/trap_small/trap_small.fbx"], "to": out}, {"ids": ["Traps_def456/fbx/trap_small/trap_small.fbx"], "to": "--force"},
                 {"ids": ["Traps_def456/fbx/trap_small/trap_small.fbx"], "to": out, "format": "--force"}, {"ids": ["Traps_def456/fbx/trap_small/trap_small.fbx"], "to": "relative/folder"}):
        r = call("pull", args)
        assert r["isError"] and not os.path.exists(f"{out}/Traps_def456"), (args, r)
    assert call("search", {"query": "--force"})["isError"]
    ok("a value is never read as --force")

    r = call("pull", {"ids": [crate, "Crates_abc123/no/such.fbx"], "to": out, "format": "raw"})
    d = r["structuredContent"]
    assert not r.get("isError") and len(d["pulled"]) == 1 and d["failed"][0]["id"] == "Crates_abc123/no/such.fbx", r
    assert os.path.isfile(f"{out}/Crates_abc123/fbx/crate_big/crate_big.fbx") and os.path.isfile(f"{out}/licences/Crates_abc123.txt")
    line = open(f"{out}/AssetShelf.provenance.jsonl").read()
    assert '"name":"crate_big"' in line and '"credit":"Crates by Someone"' in line and '"conditions":["credit-required"]' in line, line
    ok("pull copies a clean pack's asset, with its provenance line and licence; a wrong id is reported beside it")

    loose = "Loose_ghi789/fbx/barrel_old/barrel_old.fbx"
    r = call("pull", {"ids": [loose], "to": out, "format": "raw"})
    assert ("refused" if r.get("isError") else "pulled") == unscanned, (unscanned, r)
    assert os.path.exists(f"{out}/Loose_ghi789") == (unscanned == "pulled")
    ok(f"a pack nobody scanned: {unscanned}, as the command does")
    r = call("pull", {"ids": ["Traps_def456/fbx/trap_small/trap_small.fbx", loose], "to": f"{s}/out-forced", "format": "raw", "force": True})
    assert not r.get("isError") and len(r["structuredContent"]["pulled"]) == 2 and os.path.isfile(f"{s}/out-forced/Traps_def456/fbx/trap_small/trap_small.fbx"), r
    ok("force: true pulls them")

    # a pack whose scan could not see all of it is half unscanned: show says so, and pull refuses it like the others
    half = "Half_pqr678/fbx/fence_low/fence_low.fbx"
    assert call("show", {"id": "Half_pqr678"})["structuredContent"]["safety"] == "review (incomplete)"
    r = call("pull", {"ids": [half], "to": out, "format": "raw"})
    assert r["isError"] and "not checked for code all the way" in r["content"][0]["text"] and not os.path.exists(f"{out}/Half_pqr678"), r
    r = call("pull", {"ids": [half], "to": f"{s}/out-forced", "format": "raw", "force": True})
    assert not r.get("isError") and os.path.isfile(f"{s}/out-forced/Half_pqr678/fbx/fence_low/fence_low.fbx"), r
    ok("a pack whose scan could not see all of it: show says incomplete, pull refuses it, force: true pulls it")
    # what such a scan did find is not lost with its verdict: a program beside the folder it could not read
    with open(f"{s}/lib/index/Half_pqr678/safety.json", "w") as f:
        f.write('{"level":"danger","complete":false,"findings":[{"level":"danger","rule":"Executable or library","path":"raw/setup.exe","detail":""}]}')
    assert call("show", {"id": "Half_pqr678"})["structuredContent"]["safety"] == "danger (incomplete)"
    r = call("pull", {"ids": [half], "to": out, "format": "raw"})
    said = r["content"][0]["text"]
    assert r["isError"] and "can run code (Executable or library: raw/setup.exe)" in said and "could not read all of the pack" in said and not os.path.exists(f"{out}/Half_pqr678"), r
    ok("a program found by such a scan: show says danger (incomplete), and the refusal names it")

    r = call("licences", {"project": f"{s}/game"})
    d = r["structuredContent"]
    assert [x["title"] for x in d["packs"]][1:] == ["Loose Barrels", "River Rocks", "Spring Traps", "Wooden Crates", "Wooden Crates"] and d["markdown"].startswith("# Third-party licences"), r
    assert call("licences", {"project": f"{s}/nothing-here"})["isError"]
    r = call("licences", {"project": f"{s}/many"})
    assert not r.get("isError") and "Note: There are more than 200 lists" in r["content"][0]["text"] and len(r["structuredContent"]["notes"]) == 1, r["content"][0]
    ok("licences as a tool, with what it left out in the short text")

    # a pull that is stopped half-way: the picture is a pipe that gives its first bytes and then waits, as a slow disk would
    slow_id, picture = "Slow_mno345/fbx/lantern/lantern.fbx", f"{s}/lib/packs/Slow_mno345/raw/fbx/lantern/textures/wood.png"
    there = f"{s}/out-slow/Slow_mno345/fbx/lantern/textures/wood.png"
    os.remove(picture); os.mkfifo(picture)
    pipe = os.open(picture, os.O_RDWR); os.write(pipe, b"the first part of a pict")
    n += 1
    send({"jsonrpc": "2.0", "id": n, "method": "tools/call", "params": {"name": "pull", "arguments": {"ids": [slow_id], "to": f"{s}/out-slow", "format": "raw"}}})
    def parts():  # the copy's temporary files: "<file>.<random>.part" beside the file
        folder = os.path.dirname(there)
        return [f for f in os.listdir(folder) if f.endswith(".part")] if os.path.isdir(folder) else []
    for _ in range(600):
        if os.path.exists(there) or parts():
            break
        time.sleep(0.1)
    else:
        raise SystemExit("the slow pull never started copying")
    send({"jsonrpc": "2.0", "method": "notifications/cancelled", "params": {"requestId": n}})
    call("views", {})  # answers only once the stopped pull is gone: one command at a time
    assert not os.path.exists(there), "a pull stopped half-way left a cut-off file under the real name"
    assert all(f.startswith("wood.png.") for f in parts()), parts()
    os.close(pipe); os.remove(picture)
    open(picture, "w").write("the whole picture\n")
    r = call("pull", {"ids": [slow_id], "to": f"{s}/out-slow", "format": "raw"})
    assert not r.get("isError") and there in r["structuredContent"]["pulled"][0]["files"], r
    assert open(there).read() == "the whole picture\n" and not parts(), os.listdir(os.path.dirname(there))
    assert open(f"{s}/out-slow/AssetShelf.provenance.jsonl").read().count("\n") == 1
    ok("a pull stopped half-way leaves no cut-off file, and the next pull copies it whole")

    m = ask("tools/call", {"name": "delete_everything", "arguments": {}})
    assert m["error"]["code"] == -32602, m
    assert ask("no/such/method")["error"]["code"] == -32601
    ok("an unknown tool and an unknown method are protocol errors")

    def slow():  # a search by meaning whose add-on never answers; gives the add-on's process
        global n
        n += 1
        if os.path.exists(f"{s}/slow.pid"):
            os.remove(f"{s}/slow.pid")
        send({"jsonrpc": "2.0", "id": n, "method": "tools/call", "params": {"name": "search", "arguments": {"meaning": "a crate"}}})
        for _ in range(600):
            if os.path.exists(f"{s}/slow.pid") and open(f"{s}/slow.pid").read().strip():
                started.append(int(open(f"{s}/slow.pid").read()))
                return started[-1]
            time.sleep(0.1)
        raise SystemExit("the slow call never started")

    def running(pid):
        try:
            os.kill(pid, 0)
            return True
        except ProcessLookupError:
            return False

    def stopped(pid):
        for _ in range(100):
            if not running(pid):
                return True
            time.sleep(0.1)
        return False

    pid = slow()
    send({"jsonrpc": "2.0", "method": "notifications/cancelled", "params": {"requestId": n}})
    assert stopped(pid), "the add-on outlived a cancelled call"
    assert ask("ping")["result"] == {}
    ok("a cancelled call stops what it started, and the server goes on")

    pid = slow()
    p.stdin.close()
    assert p.wait(30) == 0, p.returncode
    assert stopped(pid), "the add-on outlived the server"
    rest = (buf + p.stdout.read()).splitlines()
    assert all(json.loads(l).get("jsonrpc") == "2.0" for l in lines + rest), rest
    ok("stdout held protocol messages only; the server ends with its client, and so does a call still running")
finally:
    if p.poll() is None:
        p.kill()
    for pid in started:  # nothing of the check stays behind, also when it failed
        try:
            os.kill(pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
PY
grep -q "shelf mcp: find ok" "$s/mcp.stderr" && ok "the log goes to stderr" || bad "the log goes to stderr"

# ---- shelf licences ----
md=$(shelf licences --project "$s/game" 2>"$s/licences.stderr") || bad "shelf licences: $(cat "$s/licences.stderr")"
has() { [[ $md == *"$1"* ]] && ok "licences: $2" || bad "licences: $2
$md"; }
has "### Wooden Crates" "a pack that was sent"
has "- Creator: Someone" "its creator"
has "- Licence: CC-BY 4.0" "its licence"
has "- Credit: Crates by Someone" "the credit line of an old line, from the library"
# who answers for an old line: only the pack of the same title and source page
shelf licences --project "$s/game" --json 2>/dev/null | python3 -I -c '
import json, sys
d = json.load(sys.stdin)
by = {(p["title"], p["source"]): p for p in d["packs"]}
ours, theirs = by["Wooden Crates", "https://example.com/crates"], by["Wooden Crates", "https://other.example/someone-elses-crates"]
assert ours["credit"] == "Crates by Someone" and not ours["creditMissing"], ours
assert theirs["credit"] == "" and theirs["creditMissing"] and theirs["conditions"] == [] and theirs["creator"] == "Another Maker", theirs
shared, alone = by["Loose Barrels", ""], by["Spring Traps", ""]
assert shared["credit"] == "" and shared["creditMissing"], shared
assert alone["credit"] == "Traps by A Trapper" and alone["conditions"] == ["credit-required"], alone
assert d["credits"].count("Crates by Someone") == 1 and len(d["credits"]) == 3, d["credits"]
' && ok "licences: another pack of the same title never lends its credit line; a title one pack alone has does" || bad "licences: a credit line from the wrong pack"
[[ $(grep -c "library has no pack with this title and source page" <<<"$md") == 2 ]] && ok "licences: such a credit is flagged as not recorded" || bad "licences: an unsettled credit is not flagged
$md"
has "- Source: <https://example.com/crates> (Example)" "its source page"
has "- Acquired: 2026-11-02" "when it was acquired"
has "- In this project: 2 assets (crate\_big, crate\_small), from 2026-12-01 to 2026-12-10, by Unreal, shelf pull" "its assets and the dates"
has "- Credit: River Rocks by Stone Person (example.com/rocks)" "a pack pulled into a folder of the project, with the credit its line carries"
has "- Conditions: credit-required, no-ai-training" "the licence's conditions"
has "- Acquired: 2026-12-04"$'\n' "a time stamp cut to its day"
has "the licence asks for one, but no credit line is recorded" "a credit that is asked for and missing is said"
has '### Lamps\](https://evil.example) \<script\>x\</script\>' "a title cannot become a link or a tag"
has "- Source: javascript:alert(1)" "a page that is not https is not a link"
[[ $(grep -c '^## Credits' <<<"$md") == 1 && $md == *'- Creator: Mallory \#\# Credits'* ]] && ok "licences: a name cannot start a heading" || bad "licences: a name cannot start a heading"
grep -q "1 line of the list could not be read" "$s/licences.stderr" && ok "licences: a broken line is counted, on stderr" || bad "licences: a broken line is counted"
shelf licences --project "$s/game" --out "$s/game/THIRD-PARTY.md" >/dev/null 2>&1 && [[ "$(cat "$s/game/THIRD-PARTY.md")" == "$md" ]] && ok "licences: --out writes the same text" || bad "licences: --out"
shelf licences --project "$s/game" --out "$s/game/THIRD-PARTY.md" >/dev/null 2>&1 && ok "licences: --out replaces its own file" || bad "licences: --out replaces its own file"
# never through a link: one lying under the name the temporary file once had ("<out>.part") is left alone with what
# it points at, and a link where the file itself goes is refused
echo keep > "$s/victim"; ln -s "$s/victim" "$s/game/CREDITS.md.part"
shelf licences --project "$s/game" --out "$s/game/CREDITS.md" >/dev/null 2>&1 && [[ $(cat "$s/victim") == keep && -L "$s/game/CREDITS.md.part" && ! -L "$s/game/CREDITS.md" && "$(cat "$s/game/CREDITS.md")" == "$md" ]] \
  && ok "licences: --out does not write through a link named like a temporary file" || bad "licences: --out wrote through a link: the file it points at holds $(head -c 60 "$s/victim")"
[[ -z $(find "$s/game" -maxdepth 1 -name '*.part' ! -type l) ]] && ok "licences: --out leaves no temporary file" || bad "licences: --out left $(find "$s/game" -maxdepth 1 -name '*.part' ! -type l)"
cp "$s/game/CREDITS.md" "$s/ours.md"; echo "<!-- changed -->" >> "$s/ours.md"; ln -s "$s/ours.md" "$s/game/LINKED.md"; was=$(cat "$s/ours.md")
said=$(shelf licences --project "$s/game" --out "$s/game/LINKED.md" 2>&1 >/dev/null) && bad "licences: --out wrote where a link is" || true
[[ $said == *"is a link"* && -L "$s/game/LINKED.md" && $(cat "$s/ours.md") == "$was" ]] && ok "licences: --out refuses a link where the file goes" || bad "licences: --out and a link where the file goes: $said"
rm "$s/game/CREDITS.md" "$s/game/CREDITS.md.part" "$s/game/LINKED.md"
echo "# My game" > "$s/game/README.md"
! shelf licences --project "$s/game" --out "$s/game/README.md" >/dev/null 2>&1 && [[ "$(cat "$s/game/README.md")" == "# My game" ]] && ok "licences: --out never replaces a file it did not write" || bad "licences: --out replaced a file it did not write"
! shelf licences --project "$s/out-cli-none" >/dev/null 2>&1 && ok "licences: a folder with no list is an error" || bad "licences: a folder with no list is an error"

# which folders are searched, and that a search cut short says so
shelf licences --project "$s/plain" 2>/dev/null | grep -q "^### Wooden Crates" && ok "licences: a folder named Library is searched like any other" || bad "licences: a pull into <project>/Library/props is not in the file"
u=$(shelf licences --project "$s/unity" 2>/dev/null) && [[ $u == *"### River Rocks"* && $u != *"Engine Cache"* ]] && ok "licences: a Unity project's own Library is not searched" || bad "licences: a Unity project's Library"
shelf licences --project "$s/many" --json 2>"$s/many.stderr" | python3 -I -c '
import json, sys
d = json.load(sys.stdin)
assert len(d["lists"]) == 200 and len(d["notes"]) == 1 and "more than 200 lists" in d["notes"][0], (len(d["lists"]), d["notes"])
' && grep -q "shelf licences: There are more than 200 lists" "$s/many.stderr" && ok "licences: more lists than are read is said (stderr and notes)" || bad "licences: more than 200 lists is not said"
! shelf licences --project "$s/wide" >/dev/null 2>"$s/wide.stderr" && grep -q "was stopped at 50,000 folders" "$s/wide.stderr" && ok "licences: a search that was cut short and found nothing says so" || bad "licences: the search is not bounded: $(cat "$s/wide.stderr")"
cp "$s/unity/Assets/Props/AssetShelf.provenance.jsonl" "$s/wide/"
w=$(shelf licences --project "$s/wide" 2>"$s/wide.stderr") && [[ $w == *"### River Rocks"* && $w != *"Many Lists"* ]] && grep -q "was stopped at 50,000 folders" "$s/wide.stderr" \
  && ok "licences: a search that was cut short gives what it found, with a note" || bad "licences: the search is not bounded: $(cat "$s/wide.stderr")"
! shelf licences --project "$s/home" >/dev/null 2>"$s/home.stderr" && grep -q "your home folder" "$s/home.stderr" && ok "licences: the home folder is not taken for a project" || bad "licences: the home folder was searched"
echo "all passed"; rm -rf "${s:?}"
