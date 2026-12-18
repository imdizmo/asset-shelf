#!/usr/bin/env bash
# Every check in one go: tests/run-all.sh [sh] [cs] [py]   (no argument: all three kinds)
#   sh  every tests/*.sh but this one
#   cs  every C# check project under tests/ (tests/<Name>/<Name>.csproj), with dotnet run; not one that a tests/*.sh
#       names outside its comments: that script builds it and runs it with the arguments it needs, and is its check
#   py  every tests/*.py, and "python3 -I tools/<tool>.py --self-check" for every tool that has that string in it
#       (tools/removed.py and tools/library_lock.py check themselves when run with no argument)
# The checks are found by those names, not listed here: a new one only needs the right name. One line per check:
# passed, failed (with the end of what it printed) or skipped. A check that cannot run because a program it needs is
# missing says so and exits 0: it is told from the last line it printed, "skipped: <why>" (also read: "<its name>
# skipped: <why>", "<its name>: skipped, <why>", "... nothing checked"). A check that only leaves a part out says
# more after that line and counts as passed. A failure does not stop the others; the exit code is 1 when any failed.
set -uo pipefail
shopt -s nullglob
cd "$(dirname "$0")/.."
for k in "$@"; do
    [[ "$k" == sh || "$k" == cs || "$k" == py ]] || { echo "usage: tests/run-all.sh [sh] [cs] [py]" >&2; exit 2; }
done
kinds=" ${*:-sh cs py} "
# a check that builds must leave nothing running behind it and needs no network: no compile servers, and none of the
# usage reports .NET and Avalonia send from a build (Avalonia's sender stays up for half a minute after each one)
export UseSharedCompilation=false MSBUILDDISABLENODEREUSE=1 DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 AVALONIA_TELEMETRY_OPTOUT=1
scratch="${HOME}/.cache/asset-shelf/scratch"
mkdir -p "$scratch"
out="$(mktemp "$scratch/run-all.XXXXXX")"  # what the running check prints; on disk, /tmp is often memory
trap 'rm -f "${out:?}"' EXIT
passed=0; failed=0; skipped=0

have() { command -v "$1" >/dev/null 2>&1; }
skip() { skipped=$((skipped + 1)); echo "skipped  $1: $2"; }
skipline='^[[:space:]]*(skip(ped|ping)?([:,][[:space:]]*|[[:space:]]+|$)|[^[:space:]]+[[:space:]]+skipped[:,][[:space:]]*)'
whyskipped() { # sets why and succeeds when the last line the check printed says that it did not run
    local last low
    last="$(grep -v '^[[:space:]]*$' "$out" | tail -n 1)"; last="${last%$'\r'}"
    low="$(tr '[:upper:]' '[:lower:]' <<<"$last")"
    if [[ "$low" =~ $skipline ]]; then why="${last:${#BASH_REMATCH[0]}}"
    elif [[ "$low" =~ nothing\ checked\.?[[:space:]]*$ ]]; then why="$last"
    else return 1; fi
}
wrapped() { # <project>: one of the tests/*.sh names its folder in a command
    local name; name="$(basename "$(dirname "$1")")"
    # to /dev/null, not -q: with pipefail a grep that stops reading at the first match fails the one before it
    grep -h -v '^[[:space:]]*#' tests/*.sh | grep -E "tests/$name([^[:alnum:]_.-]|\$)" >/dev/null
}
run() { # <name shown> <command...>
    local name="$1" code=0 start=$SECONDS why; shift
    "$@" >"$out" 2>&1 </dev/null || code=$?
    if ((code != 0)); then
        failed=$((failed + 1)); echo "failed   $name (exit code $code, $((SECONDS - start)) s)"
        tail -n 30 "$out" | sed 's/^/    | /'
    elif whyskipped; then
        skip "$name" "${why:-it did not say why}"
    else
        passed=$((passed + 1)); echo "passed   $name ($((SECONDS - start)) s)"
    fi
}

if [[ "$kinds" == *" sh "* ]]; then
    for f in tests/*.sh; do
        [[ "$f" == tests/run-all.sh ]] || run "$f" bash "$f"
    done
fi
if [[ "$kinds" == *" cs "* ]]; then
    for p in tests/*/*.csproj; do
        if wrapped "$p"; then continue; fi
        if have dotnet; then run "$p" dotnet run --project "$p" -c Release; else skip "$p" "dotnet is not installed"; fi
    done
fi
if [[ "$kinds" == *" py "* ]]; then
    py=""
    # the checkout's own tools/.venv first (what the tools are run with); each is tried, not just looked for: Windows
    # has a python3 that only opens the Store
    for c in tools/.venv/bin/python tools/.venv/Scripts/python python3 python; do
        if "$c" -I -c "" >/dev/null 2>&1; then py="$c"; break; fi
    done
    for f in tests/*.py tools/*.py; do
        arg=()
        if [[ "$f" == tools/* ]]; then
            if grep -q -e '--self-check' "$f"; then arg=(--self-check)
            elif [[ "$f" != tools/removed.py && "$f" != tools/library_lock.py ]]; then continue; fi
        fi
        name="$f${arg[0]:+ ${arg[0]}}"
        if [[ -n "$py" ]]; then run "$name" "$py" -I "$f" ${arg[@]+"${arg[@]}"}; else skip "$name" "python3 is not installed"; fi
    done
fi
echo "$passed passed, $failed failed, $skipped skipped"
((failed == 0))
