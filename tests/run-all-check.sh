#!/usr/bin/env bash
# The check of run-all.sh itself: a made-up checkout with a check that passes, one that fails, some that are skipped
# (each worded another way), one that skips a part and passes, a tool with a self-check and one without, and C# check
# projects with and without a script of their own (dotnet is a stand-in here). The report must name each as it ended,
# and only a failure fails the run.
set -euo pipefail
command -v python3 >/dev/null || { echo "skipped: python3 is not installed"; exit 0; }
root="$(cd "$(dirname "$0")/.." && pwd)"
s="${HOME}/.cache/asset-shelf/scratch/run-all-check"
rm -rf "${s:?}"; mkdir -p "$s/tests" "$s/tools"
cp "$root/tests/run-all.sh" "$s/tests/"
echo 'echo fine' > "$s/tests/good.sh"
echo 'echo "the reason"; exit 3' > "$s/tests/bad.sh"
echo 'echo "skipped: no such program"' > "$s/tests/absent.sh"
# a skip is told from where it stands, the last line, not from one wording
echo 'echo "absent2 skipped: no such program"' > "$s/tests/absent2.sh"
echo 'echo "absent3: skipped, no such program"' > "$s/tests/absent3.sh"
echo 'echo "absent4: a program is missing, nothing checked"' > "$s/tests/absent4.sh"
# a check that leaves one part out and goes on has run: passed, not skipped
printf '%s\n' 'echo "ok one part"' 'echo "skipped: the other part (no such program)"' 'echo "skip a third part: no such program"' 'echo "all passed"' > "$s/tests/partly.sh"
# C# check projects: one that a script here builds and runs with the arguments it needs (that script is its check),
# one that only a comment names, one whose name is only the beginning of the first. The stand-in dotnet fails when asked to
# run the first directly, as the real one does without its arguments.
mkdir -p "$s/bin" "$s/tests/Wrapped" "$s/tests/Wrap" "$s/tests/Alone"
touch "$s/tests/Wrapped/Wrapped.csproj" "$s/tests/Wrap/Wrap.csproj" "$s/tests/Alone/Alone.csproj"
printf '%s\n' '#!/bin/sh' 'case "$*" in *Wrapped/Wrapped.csproj*) echo "no arguments given"; exit 9;; esac' 'echo "all passed"' > "$s/bin/dotnet"
chmod +x "$s/bin/dotnet"
printf '%s\n' '# like tests/Alone, but with arguments' 'root="$(cd "$(dirname "$0")/.." && pwd)"' 'dotnet build "$root/tests/Wrapped" >/dev/null && echo "all passed"' > "$s/tests/wrapped-check.sh"
PATH="$s/bin:$PATH"
echo 'print("skips a broken file: ok")' > "$s/tests/good.py"  # the word alone, not at the start of a line: not a skip
echo 'import sys; assert sys.argv[1:] == ["--self-check"], sys.argv' > "$s/tools/checked.py"
echo 'import sys; assert sys.argv[1:] == [], sys.argv' > "$s/tools/removed.py"
echo 'raise SystemExit("a tool without a self-check must not be run")' > "$s/tools/plain.py"
no() { echo "FAIL: $1"; cat "$s/report"; exit 1; }
has() { grep -q -F -x -e "$1" "$s/report" || no "no line: $1"; }
shape() { sed -E 's/ \([0-9]+ s\)$//; s/, [0-9]+ s\)$/)/' > "$s/report"; }  # the timings out
bash "$s/tests/run-all.sh" | shape && no "a failed check did not fail the run"
has "passed   tests/good.sh"; has "failed   tests/bad.sh (exit code 3)"; has "    | the reason"
has "skipped  tests/absent.sh: no such program"; has "passed   tests/good.py"
has "skipped  tests/absent2.sh: no such program"; has "skipped  tests/absent3.sh: no such program"
has "skipped  tests/absent4.sh: absent4: a program is missing, nothing checked"; has "passed   tests/partly.sh"
has "passed   tests/wrapped-check.sh"; has "passed   tests/Alone/Alone.csproj"; has "passed   tests/Wrap/Wrap.csproj"
! grep -q Wrapped/Wrapped.csproj "$s/report" || no "a C# check project was run without its own script's arguments"
has "passed   tools/checked.py --self-check"; has "passed   tools/removed.py"; has "8 passed, 1 failed, 4 skipped"
! grep -q plain.py "$s/report" || no "a tool without a self-check was run"
! grep -q run-all.sh "$s/report" || no "run-all.sh ran itself"
echo "ok each check is reported as it ended"
rm "$s/tests/bad.sh"
bash "$s/tests/run-all.sh" | shape || no "a run without a failure failed"
has "8 passed, 0 failed, 4 skipped"; echo "ok a skipped check does not fail the run"
bash "$s/tests/run-all.sh" py | shape || no "the py kind alone failed"
has "3 passed, 0 failed, 0 skipped"; echo "ok one kind alone"
bash "$s/tests/run-all.sh" cs | shape || no "the cs kind alone failed"
has "2 passed, 0 failed, 0 skipped"; echo "ok a C# project with a script of its own is left to that script"
echo "all passed"; rm -rf "${s:?}"
