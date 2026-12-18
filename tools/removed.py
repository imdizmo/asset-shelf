#!/usr/bin/env python3
"""The library's list of packs taken out on purpose: <packs>/removed.json, written by the app (a pack's "Remove from
the library…"; File > Removed packs… lets one back in). A sync leaves those packs alone although the source still
has them.

    {"<pack folder>": {"title": "...", "listing": "<Fab listing id, when it has one>",
                       "game": <itch.io game id, when it has one>, "removed": "2026-12-18"}}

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
        open(os.path.join(d, 'removed.json'), 'w').write('{broken')
        try:
            without_removed(plan, d)
            raise AssertionError('a broken list must stop the sync')
        except ValueError:
            pass
    print('removed.py: ok')


if __name__ == '__main__':
    _check()
