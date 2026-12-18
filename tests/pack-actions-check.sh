#!/usr/bin/env bash
# The pack actions' check (needs dotnet): the removed list in a made-up library (an itch.io pack's game id, a removal
# that could not delete everything and "Delete again"), and how the app reads what tools/verify_pack.py prints.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
command -v dotnet >/dev/null || { echo "skipped: dotnet is not installed"; exit 0; }
s="${HOME}/.cache/asset-shelf/scratch/pack-actions-check"
rm -rf "${s:?}"; mkdir -p "$s"
# nothing left running after the check and nothing sent: no compile server, no build node, and not the Avalonia
# build step's usage collector (it goes to the network and stays for a while)
AVALONIA_TELEMETRY_OPTOUT=1 dotnet build "$root/tests/PacksCheck" -c Release -v q -nologo -p:UseSharedCompilation=false -nodeReuse:false >/dev/null
# run as on a computer set to another language: the result must not depend on it
LC_ALL=de_DE.UTF-8 dotnet "$root/tests/PacksCheck/bin/Release/net10.0/PacksCheck.dll" "$s"
rm -rf "${s:?}"
