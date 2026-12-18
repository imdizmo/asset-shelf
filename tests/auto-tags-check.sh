#!/usr/bin/env bash
# The automatic tags check: the meaning add-on's tag step on made-up vectors and labels (no model, no pictures), and
# Asset Shelf's reading of what it writes. The made-up library lives under ~/.cache/asset-shelf/scratch/auto-tags-check.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
if ! command -v dotnet >/dev/null; then
    echo "auto-tags-check: skipped, dotnet is not installed"; exit 0
fi
dotnet build "$root/tests/AutoTagsCheck" -c Release -v q -nologo >/dev/null
"$root/tests/AutoTagsCheck/bin/Release/net10.0/AutoTagsCheck"
