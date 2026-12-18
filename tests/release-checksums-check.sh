#!/usr/bin/env bash
# The check of the release's checksum step: its own commands, taken out of .github/workflows/release.yml, run on
# made-up packages. SHA256SUMS must list every file but itself, pass for an untouched download and fail for a changed one.
set -euo pipefail
command -v sha256sum >/dev/null || { echo "skipped: sha256sum is not installed"; exit 0; }
root="$(cd "$(dirname "$0")/.." && pwd)"
s="${HOME}/.cache/asset-shelf/scratch/release-checksums-check"
rm -rf "${s:?}"; mkdir -p "$s/dist" "$s/download"
no() { echo "FAIL: $1"; exit 1; }
# the lines of the step's "run: |", from the step's name to the next step
awk '/^      - name: /{on = ($0 ~ /- name: Checksums$/); body = 0; next} on && /^        run: \|$/{body = 1; next} on && body' \
    "$root/.github/workflows/release.yml" > "$s/step.sh"
[[ -s "$s/step.sh" ]] || no "release.yml has no Checksums step with a run block"
for f in App-v1.2.3-linux-x64.tar.gz App-v1.2.3-linux-x64.AppImage App-v1.2.3-win-x64.zip; do echo "$f" > "$s/dist/$f"; done
(cd "$s" && bash -e step.sh >/dev/null) || no "the step failed"
[[ $(wc -l < "$s/dist/SHA256SUMS") == 3 ]] && ! grep -q SHA256SUMS "$s/dist/SHA256SUMS" || no "SHA256SUMS does not list the three files and only them"
echo "ok every file is listed, the list itself is not"
cp "$s/dist/SHA256SUMS" "$s/dist/App-v1.2.3-win-x64.zip" "$s/download/"
(cd "$s/download" && sha256sum -c --ignore-missing SHA256SUMS >/dev/null 2>&1) || no "an untouched download did not pass"
echo "ok one download beside the list passes"
echo changed >> "$s/download/App-v1.2.3-win-x64.zip"
! (cd "$s/download" && sha256sum -c --ignore-missing SHA256SUMS >/dev/null 2>&1) || no "a changed download passed"
echo "ok a changed download fails"
echo "all passed"; rm -rf "${s:?}"
