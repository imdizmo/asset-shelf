#!/usr/bin/env python3
"""The library's list of packs taken out on purpose: <packs>/removed.json, written by the app (a pack's "Remove from
the library…"; File > Removed packs… lets one back in). A sync leaves those packs alone although the source still
has them.

    {"<pack folder>": {"title": "...", "listing": "<Fab listing id, when it has one>",
                       "game": <itch.io game id, when it has one>, "removed": "2026-12-18"}}

A pack that is added again by hand (a free pack picked in the app) comes off the list when it has arrived: allow().

    removed.py --self-check        the list's own check (also what running it with nothing does)
"""
import json
import os


def removed(packs):
    """The list; empty when there is none. A list that cannot be read stops the sync rather than letting packs back."""
    p = os.path.join(packs, 'removed.json')
    if not os.path.exists(p):
        return {}
    with open(p, encoding='utf-8') as f:
        return json.load(f)


def without_removed(plan, packs, log=print):
    """The plan without the removed packs among its new ones: by folder name, by Fab listing (a new build of a
    listing gets a new folder name), or by itch.io game id (a game renamed by its creator gets one too). A removed
    pack that was put back by hand is on disk, so it is not 'new' and stays in the plan."""
    gone = removed(packs)
    listings = {v.get('listing') for v in gone.values()} - {None, ''}
    games = {str(v.get('game')) for v in gone.values()} - {'None', ''}  # as text: the id is a number in one file, may be text in another
    keep = [r for r in plan['new'] if r['slug'] not in gone and r.get('listing') not in listings and str(r.get('game')) not in games]
    if len(keep) != len(plan['new']):
        log(f"{len(plan['new']) - len(keep)} left alone: removed from the library on purpose")
    return dict(plan, new=keep)


def listed(gone, folder, game=None):
    """Whether a pack is on the list gone (what removed() gave): under its folder name or, with game (an itch.io
    game id), under an earlier one."""
    return folder in gone or game is not None and any(str(v.get('game')) == str(game) for v in gone.values())


def allow(packs, folder, game=None):
    """Takes a pack off the list, as "Allow again" in the app's Removed packs window does: the pack was added again
    by hand, and the indexer leaves alone every folder that is still listed. With game (an itch.io game id) the
    game's entry under an earlier folder name goes too. The list is written whole or not at all, and only when the
    pack was on it. Returns whether it was."""
    gone = removed(packs)
    keep = {k: v for k, v in gone.items() if not listed({k: v}, folder, game)}
    if len(keep) == len(gone):
        return False
    p = os.path.join(packs, 'removed.json')
    with open(p + '.part', 'w', encoding='utf-8') as f:
        json.dump(keep, f, indent=2)
    os.replace(p + '.part', p)
    return True


def _check():
    import tempfile
    with tempfile.TemporaryDirectory() as d:
        plan = {'new': [{'slug': 'A_1'}, {'slug': 'B_2', 'listing': 'L2'}, {'slug': 'C_3', 'listing': 'L3'}], 'updated': [{'slug': 'A_1'}]}
        assert without_removed(plan, d) == plan  # no list: nothing changes
        json.dump({'A_1': {'title': 'A'}, 'B_old': {'title': 'B', 'listing': 'L2'}}, open(os.path.join(d, 'removed.json'), 'w'))
        out = without_removed(plan, d, log=lambda *_: None)
        assert [r['slug'] for r in out['new']] == ['C_3'] and out['updated'] == plan['updated']
        # an itch.io game is known by its id, whatever its folder is called now and however the id was written down
        plan = {'new': [{'slug': 'itch_new_name_7', 'game': 7}, {'slug': 'itch_other_8', 'game': 8}, {'slug': 'itch_kept_9', 'game': 9}, {'slug': 'D_4'}],
                'updated': [{'slug': 'itch_on_disk_7', 'game': 7}]}
        json.dump({'itch_old_name_7': {'title': 'G', 'game': 7}, 'itch_older_8': {'title': 'H', 'game': '8'}, 'E_5': {'title': 'E', 'game': None}},
                  open(os.path.join(d, 'removed.json'), 'w'))
        out = without_removed(plan, d, log=lambda *_: None)
        assert [r['slug'] for r in out['new']] == ['itch_kept_9', 'D_4'] and out['updated'] == plan['updated'], out
        # a pack that was added again comes off the list, alone or with the game's entry under an older name; the
        # other entries stay as they were, and a pack that was not listed leaves the file untouched
        now = lambda: json.load(open(os.path.join(d, 'removed.json')))
        assert [listed(now(), *a) for a in (('E_5',), ('itch_new_name_8', 8), ('itch_new_name_8', '8'), ('itch_new_name_8',), ('D_4',), ('itch_kept_9', 9), ('D_4', None))] \
            == [True, True, True, False, False, False, False]  # also not by an entry that has no game
        stamp = os.stat(os.path.join(d, 'removed.json')).st_mtime_ns
        assert not allow(d, 'D_4') and not allow(d, 'itch_kept_9', 9) and os.stat(os.path.join(d, 'removed.json')).st_mtime_ns == stamp
        assert allow(d, 'E_5') and sorted(now()) == ['itch_old_name_7', 'itch_older_8'] and now()['itch_older_8'] == {'title': 'H', 'game': '8'}
        assert allow(d, 'itch_old_name_7') and sorted(now()) == ['itch_older_8']
        assert allow(d, 'itch_new_name_8', 8) and now() == {} and os.listdir(d) == ['removed.json'], os.listdir(d)
        assert without_removed(plan, d) == plan  # and the sync offers them as new again
        open(os.path.join(d, 'removed.json'), 'w').write('{broken')
        for reads in (lambda: without_removed(plan, d), lambda: allow(d, 'A_1')):
            try:
                reads()
                raise AssertionError('a broken list must stop the sync')
            except ValueError:
                pass
        assert open(os.path.join(d, 'removed.json')).read() == '{broken'  # and is never written over
    print('removed.py: ok')


if __name__ == '__main__':
    _check()
