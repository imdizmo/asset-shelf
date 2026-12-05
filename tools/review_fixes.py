#!/usr/bin/env python3
"""Copies the texture fixes chosen in the review server's material viewer (/review/view) into the library: each pack
gets materials.fix.json ({model file: {material: {role: picture}}}, paths relative to the pack folder), which every
Blender step of Asset Shelf follows (asset_shelf_bridge.known_materials). The server only reads the library, so this
runs where the library is writable.

    python3 tools/review_fixes.py --server http://<team server>:8781 --packs <library>/packs

A pack whose fixes were all taken back loses its file. Prints what changed; models made before (review GLBs, the
library index) are made again only when asked (shelf_to_review.py after deleting the GLB, index_library.py --redo).
"""
import json, os, sys, urllib.request

ROLES = ('base', 'normal', 'rough')


def main():
    args = sys.argv[1:]
    opt = lambda k, d: args[args.index(k) + 1] if k in args else d  # noqa: E731
    if '--server' not in args or '--packs' not in args:
        sys.exit(__doc__)
    server = opt('--server', '').rstrip('/')
    packs = os.path.expanduser(opt('--packs', ''))
    fixes = json.load(urllib.request.urlopen(server + '/review/fixes', timeout=60))
    want, skipped = {}, []
    for key, entry in fixes.items():
        pack, source = entry.get('pack'), entry.get('source')
        if not isinstance(pack, str) or not isinstance(source, str) or '/' in pack or pack.startswith('.'):
            skipped.append(key)
            continue
        mats = want.setdefault(pack, {}).setdefault(source, {})
        for name, roles in entry.items():
            if isinstance(roles, dict):
                mats[name] = {r: v['file'] for r, v in roles.items() if r in ROLES and isinstance(v, dict) and isinstance(v.get('file'), str)}
    for pack in sorted(set(want) | {p for p in os.listdir(packs) if os.path.isfile(os.path.join(packs, p, 'materials.fix.json'))}):
        root = os.path.realpath(os.path.join(packs, pack))
        if not root.startswith(os.path.realpath(packs) + os.sep) or not os.path.isdir(root):
            print('no such pack:', pack)
            continue
        path = os.path.join(root, 'materials.fix.json')
        old = json.load(open(path)) if os.path.isfile(path) else {}
        new = want.get(pack, {})
        if new == old:
            continue
        if new:
            with open(path + '.tmp', 'w') as f:
                json.dump(new, f, indent=1)
            os.replace(path + '.tmp', path)
        else:
            os.remove(path)
        changed = sorted({m for m in set(old) | set(new) if old.get(m) != new.get(m)})
        print(f'{pack}: {len(changed)} models changed', *[f'  {m}' for m in changed], sep='\n')
    for k in skipped:
        print('not written (the set does not name its pack and model file):', k)


if __name__ == '__main__':
    main()
