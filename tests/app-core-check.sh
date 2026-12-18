#!/usr/bin/env bash
# The app core's check (tests/AppCoreCheck): a made-up library with unreadable index files, the export cache's
# folders and size limit, a Unity send that fails and is tried again, and how tools are run (both pipes, a time
# limit, a child killed for memory). No window, network, Blender, Unreal or Unity; the real library is not touched.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
if ! command -v dotnet >/dev/null; then echo "skipped: dotnet is not installed"; exit 0; fi
# SHELF_CHECK_SCRATCH: another place for the made-up files (default ~/.cache/asset-shelf/scratch)
s="${SHELF_CHECK_SCRATCH:-${HOME}/.cache/asset-shelf/scratch}/app-core-check"
rm -rf "${s:?}"; mkdir -p "$s"
trap 'rm -rf "${s:?}"' EXIT
# no compile server or build node is left running after the check
dotnet build "$root/tests/AppCoreCheck" -c Release -v q -nologo -p:UseSharedCompilation=false -nodeReuse:false >"$s/build.log" 2>&1 \
  || { cat "$s/build.log"; echo "FAIL the check did not build"; exit 1; }
"$root/tests/AppCoreCheck/bin/Release/net10.0/AppCoreCheck" "$s/run"
