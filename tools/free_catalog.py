#!/usr/bin/env python3
"""One catalog of free assets to browse in the app (File > Browse free assets…): what each source shows of a pack or
an asset (name, publisher, picture, description, licence, tags, formats, its page), and nothing downloaded.

    free_catalog.py --out <catalog.json> [--packs <packs dir>: marks what is already in the library]

Sources:
  Free Game Dev Assets (github.com/TMHSDigital/Free-Game-Dev-Assets): a catalog kept by others, its data CC0, of
      publishers and packs (Kenney, Quaternius, KayKit and several hundred more), each licence read at its source and
      dated. Its data.json is read as it is; its pictures stay on its site.
  Poly Haven and ambientCG: their own public APIs (the same calls as free_sync.py), CC0; these can be added to the
      library from the app. Poly Haven's HDRIs and ambientCG's HDRIs, decals, atlases and models are listed to browse.
  Quaternius: the packs on its front page (one page read, as a visitor's browser does), CC0; each links to its page.
Kenney's own site is not read: its robots.txt asks automated readers to stay out, so only the Kenney packs the
Free Game Dev Assets catalog lists are shown.
A source that does not answer keeps its rows from the catalog already at --out.
"""
import importlib.util
import json
import os
import sys
import time
import urllib.parse

HERE = os.path.dirname(os.path.abspath(__file__))
FGDA = 'https://tmhsdigital.github.io/Free-Game-Dev-Assets/'
# pictures are only ever fetched from these hosts (the app checks the same list)
HOSTS = {'tmhsdigital.github.io', 'cdn.polyhaven.com', 'acg-media.struffelproductions.com', 'quaternius.com'}
MAX_ROWS = 20000


def log(m):
    print(time.strftime('%H:%M:%S'), m, flush=True)


def text(v, n):
    return ' '.join(str(v or '').split())[:n]


def words(v, n=12):
    return [text(x, 40) for x in (v if isinstance(v, list) else [])[:n] if x]


def https(u, hosts=None):
    """The link when it is https (and on one of hosts, when given), else ''."""
    p = urllib.parse.urlparse(str(u or ''))
    return str(u) if p.scheme == 'https' and p.hostname and (hosts is None or p.hostname in hosts) else ''


def free_game_dev_assets(fs):
    out = []
    for e in fs.get(FGDA + 'data.json')['entries']:
        if e.get('status') not in (None, 'active') or not https(e.get('url')):
            continue
        # a free pack on itch.io can be added by the itch.io sync (itch_sync.py --free <its page>)
        u = urllib.parse.urlparse(e['url'])  # a pack's page has a path; a publisher's front page has none
        itch = (u.hostname or '').endswith('.itch.io') and u.path.strip('/') != '' and e.get('category') != 'tools'
        out.append({'id': 'fgda:' + text(e.get('id'), 100), 'source': 'Free Game Dev Assets', 'title': text(e.get('name'), 120),
                    'publisher': text(e.get('publisher'), 80), 'category': text(e.get('category'), 30), 'licence': text(e.get('license'), 40),
                    'credit': bool(e.get('attribution_required')), 'commercial': e.get('commercial') is True,
                    'summary': text(e.get('summary'), 900), 'tags': words((e.get('subcategories') or []) + (e.get('tags') or [])),
                    'formats': words(e.get('formats')), 'thumb': https(FGDA + str((e.get('thumb') or {}).get('path') or ''), HOSTS) if e.get('thumb') else '',
                    'url': https(e.get('url')), 'licence_url': https(e.get('license_url')), 'verified': text(e.get('verified'), 10),
                    'get': 'itch' if itch else '', 'get_id': e['url'] if itch else ''})
    return out


def from_api(fs, source, name, rows):
    return [{'id': f'{source}:{r["id"]}', 'source': name, 'title': text(r['title'], 120), 'publisher': text(r.get('author') or name, 80),
             'category': 'materials' if r['kind'] == 'material' else '3d', 'licence': 'CC0', 'credit': False, 'commercial': True,
             'summary': text(', '.join(r.get('categories') or []), 300), 'tags': words(r.get('tags')), 'formats': [],
             'thumb': https(r.get('thumb'), HOSTS), 'url': https(r.get('url')), 'licence_url': '', 'verified': '',
             'get': source, 'get_id': r['id']} for r in rows]


def polyhaven_hdris(fs):
    """Poly Haven's HDRIs, to browse: free_sync.py downloads its models and textures only."""
    rows = [{'id': aid, 'title': a.get('name') or aid, 'kind': 'hdri', 'categories': a.get('categories', []), 'tags': a.get('tags', []),
             'author': ', '.join(a.get('authors', {})), 'url': f'https://polyhaven.com/a/{urllib.parse.quote(aid)}',
             'thumb': f'https://cdn.polyhaven.com/asset_img/thumbs/{urllib.parse.quote(aid)}.png?width=256&height=256'}
            for aid, a in fs.get('https://api.polyhaven.com/assets?t=hdris').items()]
    return [dict(r, category='hdri', get='', get_id='') for r in from_api(fs, 'polyhaven', 'Poly Haven', rows)]


def ambientcg_others(fs):
    """What ambientCG has besides materials (HDRIs, decals, atlases, models), to browse: its newer API, which says each
    asset's type. Materials come from free_sync.py's list, which can download them."""
    rows, url = [], 'https://ambientcg.com/api/v3/assets?limit=250&offset=0&include=title,type,thumbnails,tags'
    for _ in range(40):  # a page is 250; the whole library is a dozen pages
        page = fs.get(url)
        rows += [{'id': a['id'], 'title': a.get('title') or a['id'], 'kind': a.get('type') or '', 'categories': [], 'tags': a.get('tags', []),
                  'author': 'ambientCG', 'thumb': (a.get('thumbnails') or {}).get('256-PNG', ''),
                  'url': f"https://ambientcg.com/view?id={urllib.parse.quote(a['id'])}"} for a in page.get('assets', []) if a.get('type') != 'material']
        url = https(page.get('nextPageHttp'), {'ambientcg.com'})
        if not url or not page.get('assets'):
            break
    return [dict(r, category='3d' if k['kind'] == '3d-model' else text(k['kind'], 30) or 'other', get='', get_id='') for r, k in zip(from_api(fs, 'ambientcg', 'ambientCG', rows), rows)]


def quaternius(fs, listed):
    """The packs on quaternius.com's front page (name, picture, tags), but those already in listed (page links)."""
    import html, re
    page = fs.get('https://quaternius.com/', binary=True).decode('utf-8', 'replace')
    out = []
    for m in re.finditer(r'<a href="/packs/([a-z0-9]+)\.html"\s*>\s*<img[^>]*src="(/assets/images/thumbnails/[A-Za-z0-9_.-]+)"[^>]*>\s*</a>\s*'
                         r'<div class="PackText">([^<]{1,120})((?:(?!<a href="/packs/).){0,1500})', page, re.S):
        slug, thumb, title, rest = m.groups()
        url = f'https://quaternius.com/packs/{slug}.html'
        if url in listed:
            continue
        tags = [html.unescape(t).strip() for t in re.findall(r'<div class="viewtag tags">([^<]{1,40})</div>', rest)]
        out.append({'id': 'quaternius:' + slug, 'source': 'Quaternius', 'title': text(html.unescape(title), 120), 'publisher': 'Quaternius', 'category': '3d',
                    'licence': 'CC0', 'credit': False, 'commercial': True, 'summary': '', 'tags': words(tags), 'formats': [],
                    'thumb': https('https://quaternius.com' + thumb, HOSTS), 'url': url, 'licence_url': '', 'verified': '', 'get': '', 'get_id': ''})
    return out


def main():
    args = sys.argv[1:]

    def opt(name):
        return args[args.index(name) + 1] if name in args and args.index(name) + 1 < len(args) else None
    out = opt('--out')
    if not out:
        sys.exit(__doc__)
    spec = importlib.util.spec_from_file_location('free_sync', os.path.join(HERE, 'free_sync.py'))
    fs = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(fs)
    try:
        old = json.load(open(out))['rows']
    except (OSError, ValueError, KeyError, TypeError):
        old = []
    rows = []
    for name, read in (('Free Game Dev Assets', lambda: free_game_dev_assets(fs)),
                       ('Poly Haven', lambda: from_api(fs, 'polyhaven', 'Poly Haven', fs.catalog_polyhaven()) + polyhaven_hdris(fs)),
                       ('ambientCG', lambda: from_api(fs, 'ambientcg', 'ambientCG', fs.catalog_ambientcg()) + ambientcg_others(fs)),
                       ('Quaternius', lambda: quaternius(fs, {r['url'] for r in rows}))):
        try:
            got = read()
            log(f'{name}: {len(got)}')
        except Exception as e:  # one source down does not empty the catalog
            got = [r for r in old if r.get('source') == name]
            log(f'{name}: not read ({type(e).__name__}: {str(e)[:120]}); {len(got)} kept from before')
        rows += got
    rows = rows[:MAX_ROWS]
    if opt('--packs'):
        for r in rows:
            if r['get'] in ('polyhaven', 'ambientcg'):
                r['have'] = fs.have(opt('--packs'), r['get'], {'id': r['get_id'], 'version': None}) is not None
    if not rows:
        sys.exit('no source answered')
    os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
    json.dump({'built': time.strftime('%Y-%m-%d %H:%M'), 'rows': rows}, open(out + '.tmp', 'w'))
    os.replace(out + '.tmp', out)
    log(f'{len(rows)} entries -> {out}')


if __name__ == '__main__':
    main()
