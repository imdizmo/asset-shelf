#!/usr/bin/env bash
# The check of run-all.sh itself: a made-up checkout with a check that passes, one that fails, one that is skipped,
# a tool with a self-check and one without. The report must name each as it ended, and only a failure fails the run.
set -euo pipefail
command -v python3 >/dev/null || { echo "skipped: python3 is not installed"; exit 0; }
root="$(cd "$(dirname "$0")/.." && pwd)"
s="${HOME}/.cache/asset-shelf/scratch/run-all-check"
rm -rf "${s:?}"; mkdir -p "$s/tests" "$s/tools"
cp "$root/tests/run-all.sh" "$s/tests/"
echo 'echo fine' > "$s/tests/good.sh"
echo 'echo "the reason"; exit 3' > "$s/tests/bad.sh"
echo 'echo "skipped: no such program"' > "$s/tests/absent.sh"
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
has "passed   tools/checked.py --self-check"; has "passed   tools/removed.py"; has "4 passed, 1 failed, 1 skipped"
! grep -q plain.py "$s/report" || no "a tool without a self-check was run"
! grep -q run-all.sh "$s/report" || no "run-all.sh ran itself"
echo "ok each check is reported as it ended"
rm "$s/tests/bad.sh"
bash "$s/tests/run-all.sh" | shape || no "a run without a failure failed"
has "4 passed, 0 failed, 1 skipped"; echo "ok a skipped check does not fail the run"
bash "$s/tests/run-all.sh" py | shape || no "the py kind alone failed"
has "3 passed, 0 failed, 0 skipped"; echo "ok one kind alone"
echo "all passed"; rm -rf "${s:?}"
