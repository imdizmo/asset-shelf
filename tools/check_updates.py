#!/usr/bin/env python3
"""Asks Fab and itch.io what is new or updated, and downloads nothing: the plan each sync would show is left where the
app's own sync writes it (~/.cache/asset-shelf/sync/plan.json, sync-itch/plan.json), and the app shows the counts in
its File menu. Made for a nightly timer (scripts/install-nightly-check.sh). A source that is not signed in, or a
library that is not reachable, is skipped and said so.

    check_updates.py            packs and index folders are read from ~/.config/asset-shelf/settings.json
"""
import json
import os
import subprocess
import sys

HOME = os.path.expanduser('~')
HERE = os.path.dirname(os.path.abspath(__file__))


def check(script, folder, packs, index):
    plan = os.path.join(HOME, '.cache', 'asset-shelf', folder, 'plan.json')
    os.makedirs(os.path.dirname(plan), exist_ok=True)
    try:  # written whole, then renamed: the app never reads half a plan
        r = subprocess.run([sys.executable, '-I', os.path.join(HERE, script), 'sync', '--packs', packs, '--index', index,
                            '--plan', plan + '.tmp'], timeout=1800)
    except subprocess.TimeoutExpired:
        print(f'{script}: gave up after 30 minutes')
        return False
    if r.returncode != 0 or not os.path.exists(plan + '.tmp'):
        print(f'{script}: not checked (not signed in, or the service did not answer)')
        return False
    os.replace(plan + '.tmp', plan)
    return True


def main():
    s = json.load(open(os.path.join(HOME, '.config', 'asset-shelf', 'settings.json')))
    packs, index = s.get('Packs') or '', s.get('Index') or ''
    if not os.path.isdir(packs) or not os.listdir(packs):
        sys.exit(f'the packs folder is not there or empty (a share that is not mounted?): {packs}')
    done = [check('fab_sync.py', 'sync', packs, index), check('itch_sync.py', 'sync-itch', packs, index)]
    # the free-assets catalog the app browses (File > Browse free assets…): three requests-light sources, nothing downloaded
    subprocess.run([sys.executable, '-I', os.path.join(HERE, 'free_catalog.py'), '--out',
                    os.path.join(HOME, '.cache', 'asset-shelf', 'free', 'catalog.json'), '--packs', packs], timeout=900)
    sys.exit(0 if any(done) else 1)


if __name__ == '__main__':
    main()
