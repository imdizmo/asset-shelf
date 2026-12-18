#!/usr/bin/env bash
# The library jobs' check (tests/JobsCheck): the app's lock on a made-up library against tools/library_lock.py (each
# refuses while the other holds, each renews its lock while it works, a lock is never taken from a holder that is
# alive however old it is, one nobody holds any more is taken over, also when another program has its pid by now,
# one that cannot be read is left alone, one leftover is taken over by one run at a time, letting go leaves another
# holder's lock, a tool started by the holder passes), stopping a running tool with everything it started (Verify
# files too), what the app reads from the tools' lines, failure report and plan, what waits to be indexed after a
# download that was cut off or an index run that failed, the counts a sync shows at its end, and that a pack loses the
# verdict of the files it held before as soon as a sync has replaced them: while the rest of the download goes on,
# when it waits to be indexed, and at the next library load after a sync that was cut off with nothing run after it.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
s="${SHELF_SCRATCH:-${HOME}/.cache/asset-shelf/scratch}/jobs-check"
for need in dotnet python3; do
  command -v "$need" >/dev/null || { echo "jobs-check: $need is missing, nothing checked"; exit 0; }
done
rm -rf "${s:?}"; mkdir -p "$s/bin"
dotnet build "$root/tests/JobsCheck" -c Release -v q -nologo -p:UseSharedCompilation=false -nodeReuse:false > "$s/build.log" 2>&1 || { cat "$s/build.log"; exit 1; }
check="$root/tests/JobsCheck/bin/Release/net10.0/JobsCheck"
# the second run has only python3 on its PATH: the program still has to find .NET
export DOTNET_ROOT="${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}"
# once as on a Linux desktop (the tools run in a systemd scope) ...
if command -v systemd-run >/dev/null && systemd-run --user --scope -q true 2>/dev/null; then
  "$check" "$s" scope
else
  echo "no systemd user session here: stopping a tool inside a scope is not checked"
fi
# ... and once as everywhere else (no systemd-run on the PATH, the tools are started directly)
ln -s "$(command -v python3)" "$s/bin/python3"
PATH="$s/bin" "$check" "$s" plain
echo "all passed"; rm -rf "${s:?}"
