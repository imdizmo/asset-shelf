#!/usr/bin/env bash
# Send to Godot's placement rules (safe names, inside the project, no overwriting, nothing left when a send fails) and
# how Find similar reads the shelf-meaning add-on's answer, in a made-up Godot project (tests/AppExtrasCheck).
# ASSET_SHELF_CHECK_ENGINES=1 also turns a made-up model into a .glb with Blender and imports it with Godot, headless,
# when both are installed. ASSET_SHELF_SCRATCH: another folder for the made-up files.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
command -v dotnet >/dev/null || { echo "skipped: dotnet is not installed"; exit 0; }
scratch="${ASSET_SHELF_SCRATCH:-$HOME/.cache/asset-shelf/scratch}"
out=$(dotnet build "$root/tests/AppExtrasCheck" -c Release -v q -nologo -p:UseSharedCompilation=false -nodeReuse:false 2>&1) || { echo "$out"; echo "FAIL the check did not build"; exit 1; }
exec dotnet "$root/tests/AppExtrasCheck/bin/Release/net10.0/AppExtrasCheck.dll" "$scratch" ${ASSET_SHELF_CHECK_ENGINES:+--engines}
