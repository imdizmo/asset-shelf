#!/usr/bin/env bash
# Linux: a nightly check (04:30, systemd user timer) for new and updated packs on Fab and itch.io. It downloads
# nothing; Asset Shelf shows the counts in its File menu. Run from a checkout or the release folder, after the first
# sync in the app has set up its Python packages. --remove takes the timer out.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
units="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
name=asset-shelf-updates

if [[ "${1:-}" == "--remove" ]]; then
    systemctl --user disable --now "$name.timer" 2>/dev/null || true
    rm -f -- "${units:?}/$name.service" "${units:?}/$name.timer"
    systemctl --user daemon-reload
    echo "Removed the nightly check."
    exit 0
fi

tool=""
for t in "$here/../tools/check_updates.py" "$here/tools/check_updates.py"; do
    [[ -f "$t" ]] && tool="$(realpath "$t")" && break
done
[[ -n "$tool" ]] || { echo "tools/check_updates.py not found near $here." >&2; exit 1; }
py=""
for p in "$(dirname "$tool")/.venv/bin/python3" "${XDG_DATA_HOME:-$HOME/.local/share}/asset-shelf/venv/bin/python3"; do
    [[ -x "$p" ]] && py="$p" && break
done
[[ -n "$py" ]] || { echo "The sync's Python packages are not set up yet: run a sync in Asset Shelf once, then this again." >&2; exit 1; }
# ponytail: paths systemd would need escaped are refused, not escaped
if [[ "$tool$py" == *[\"\'\`\$\\%\ ]* ]]; then
    echo "The folder path contains a space or one of \" ' \` \$ \\ %; move Asset Shelf to a plainer path and run this again." >&2
    exit 1
fi

mkdir -p "$units"
cat > "$units/$name.service" <<UNIT
[Unit]
Description=Asset Shelf: check Fab and itch.io for new and updated packs (downloads nothing)

[Service]
Type=oneshot
ExecStart=$py -I $tool
MemoryMax=1G
MemorySwapMax=0
Nice=19
UNIT
cat > "$units/$name.timer" <<UNIT
[Unit]
Description=Asset Shelf: nightly check for pack updates

[Timer]
OnCalendar=*-*-* 04:30:00
Persistent=true

[Install]
WantedBy=timers.target
UNIT
systemctl --user daemon-reload
systemctl --user enable --now "$name.timer"
echo "Nightly check installed (04:30; a missed night is caught up at the next login). Try it now: systemctl --user start $name"
