#!/usr/bin/env python3
"""The KitBash3D kits you bought (the site's "My Kits"), compared with the packs on disk, and the new or changed ones
downloaded. Kits of the free Cargo library are not covered: the site gives no full-kit download for them.

    kitbash_sync.py login --firefox       take the session of cargo-app.kitbash3d.com from Firefox (sign in there first)
    kitbash_sync.py login -               the same from stdin: the site's Cookie header (accessToken=...)
    kitbash_sync.py sync --packs <dir> --index <dir> [--plan <out.json>] [--download] [--changed <out.txt>]
                         [--failed <out.json>] [--dcc "Unreal (5.1 and earlier)"] [--resolution "2k UAsset"]
                         [--only <kit>...]
    kitbash_sync.py --self-check          checks the download on a made-up library, without the network

KitBash3D has no public API: this asks the site what its own "Download Full Kit" button asks, with your browser
session, and may stop working when the site changes. The session is kept in the system keyring (secret-tool service
asset-shelf, account kitbash) and is never renewed here, so your browser stays signed in; when it has run out (a few
days), open the site in the browser and run login again.

An Unreal download is unpacked to <packs>/kitbash_<kit>/unreal/Content; any other --dcc (for example "FBX + OBJ" with
--resolution "4K PNGs") is kept as zips in <pack>/raw/. <pack>/kitbash.json records the kit's version and files, so a
later sync knows what changed. Every file is checked against the size, and the MD5 where Amazon gives one. The kit's
page (cover, pictures, description) goes to <index>/<pack>/pack.json. Mind your licence: an Individual licence is for
one person, so keep those packs out of a library other people can read.

An update takes the old copy's place only when it is whole. A kit that is over the limits (DOWNLOAD_MAX and UNPACK_*
in this file), or does not fit on the disk, fails alone; --failed gets the kits that failed as a list of {"title",
"slug", "error"}, empty when none did. The exit code is 0 when the run went through, also with failed kits, and 3
when something else is writing to the library. When the site stops accepting the session in the middle of a run,
--changed and --failed are still written (the kits not reached are in --failed) before the tool exits with that error.
"""
import concurrent.futures as cf, contextlib, glob, hashlib, json, os, re, shutil, sqlite3, subprocess, sys, tempfile, time, zipfile
import urllib.error, urllib.parse, urllib.request

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # run with -I: the tools' own folder is not on the path
import sync_safe
from removed import without_removed
from sync_safe import ASIDE, Budget, Refused, copy_capped, download_each, gb, need_space, recover, swap_in, unchecked, write_json

HOST = 'https://cargo-app.kitbash3d.com'
PAGE = HOST + '/settings/kits'
UA = 'Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0'
KEY_FILE = os.path.expanduser('~/.config/asset-shelf/kitbash.key')
KEYRING = ['service', 'asset-shelf', 'account', 'kitbash']
STAGE = os.path.expanduser('~/.cache/asset-shelf/staging/kitbash')  # the zips of the kit being downloaded
GB = 10 ** 9
DOWNLOAD_MAX = 200 * GB     # one kit's downloads together; the site's largest are a few tens of GB
PICTURE_MAX = 30 * 10 ** 6  # one picture of a kit's page
UNPACK_TOTAL = 300 * GB     # what one kit's zips may unpack to in all,
UNPACK_ENTRY = 20 * GB      # in one file,
UNPACK_ENTRIES = 200_000    # and in how many files
FIREFOX = ['~/.mozilla/firefox', '~/.config/mozilla/firefox', '~/.var/app/org.mozilla.firefox/.mozilla/firefox',
           '~/snap/firefox/common/.mozilla/firefox', '~/Library/Application Support/Firefox/Profiles',
           os.path.join(os.environ.get('APPDATA', '~'), 'Mozilla', 'Firefox', 'Profiles')]


def log(*a):
    print(time.strftime('%H:%M:%S'), *a, flush=True)


def session():
    if shutil.which('secret-tool'):
        r = subprocess.run(['secret-tool', 'lookup', *KEYRING], capture_output=True, text=True)
        if r.stdout.strip():
            return r.stdout.strip()
    if os.path.exists(KEY_FILE):
        return open(KEY_FILE).read().strip()
    sys.exit('not signed in: run "kitbash_sync.py login --firefox"')


def store_session(s):
    """The system keyring where there is one (secret-tool); otherwise a file only the user can read."""
    if shutil.which('secret-tool'):
        subprocess.run(['secret-tool', 'store', '--label', 'Asset Shelf: KitBash3D', *KEYRING], input=s, text=True, check=True)
        return
    os.makedirs(os.path.dirname(KEY_FILE), exist_ok=True)
    with os.fdopen(os.open(KEY_FILE, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), 'w') as f:
        f.write(s)


def firefox_session():
    """The site's accessToken cookie from the most recently used Firefox profile. The cookie store is copied first
    (Firefox keeps it locked, and its newest rows are in the -wal file), into a folder only the user can read."""
    dbs = [p for root in FIREFOX for p in glob.glob(os.path.join(os.path.expanduser(root), '*', 'cookies.sqlite'))]
    for db in sorted(dbs, key=os.path.getmtime, reverse=True):
        with tempfile.TemporaryDirectory() as tmp:
            for f in glob.glob(db + '*'):
                shutil.copy(f, tmp)
            con = sqlite3.connect(os.path.join(tmp, 'cookies.sqlite'))
            try:
                row = con.execute("select value from moz_cookies where host = 'cargo-app.kitbash3d.com' and name = 'accessToken'").fetchone()
            finally:
                con.close()
        if row:
            return 'accessToken=' + row[0]
    sys.exit('no KitBash3D session in Firefox: sign in on cargo-app.kitbash3d.com there first')


def call(path, body=None, headers=None, cookie=None):
    """GET, or POST when there is a body, on the site only: the session never goes to another host, also when the
    site answers with a redirect to one (sync_safe.urlopen leaves the Cookie header out there)."""
    h = {'User-Agent': UA, 'Cookie': cookie or session(), **(headers or {})}
    req = urllib.request.Request(HOST + path, data=body, headers=h)
    try:
        return sync_safe.urlopen(req, timeout=60).read().decode('utf-8', 'replace')
    except urllib.error.HTTPError as e:
        if e.code in (401, 403):
            sys.exit('KitBash3D did not accept the session: open the site in the browser, then run login again')
        raise


def page_list(text, name):
    """A named list out of the page's embedded data."""
    i = text.find(f'"{name}":[')
    return json.JSONDecoder().raw_decode(text, i + len(name) + 3)[0] if i >= 0 else []


def site():
    """The kits page: its data (what you bought, the catalogue) and the ids of the two download calls, which change
    with every release of the site and so are read from its scripts each time."""
    html = call('/settings/kits')
    data = ''.join(json.loads(p) for p in re.findall(r'self\.__next_f\.push\(\[1,("(?:[^"\\]|\\.)*")\]\)', html))
    chunks = sorted(set(re.findall(r'/_next/static/[A-Za-z0-9_./-]+\.js', html)))

    def refs(c):
        js = sync_safe.urlopen(urllib.request.Request(HOST + c, headers={'User-Agent': UA}), timeout=60).read().decode('utf-8', 'replace')
        return re.findall(r'createServerReference\)\("([0-9a-f]{20,})",[^)]*?"(getKitLink|getLegacyKitDownloadLink)"\)', js)
    with cf.ThreadPoolExecutor(8) as pool:
        actions = {name: i for found in pool.map(refs, chunks) for i, name in found}
    if 'getKitLink' not in actions:
        sys.exit('the site has changed: its download call was not found (this tool needs an update)')
    return page_list(data, 'purchasedProducts'), page_list(data, 'cargoKits'), actions


def kits():
    products, catalogue, actions = site()
    by_name = {k['name'].lower(): k for k in catalogue}
    out = {}
    for p in products:
        m = p.get('metafields') or {}
        name = (m.get('kitName') or '').lower()
        if not name:
            continue
        s3 = m.get('s3FileName')
        out[name] = {'kit': name, 'title': p['title'], 'legacy': True, 'renderers': m.get('renderers') or {},
                     's3': s3 if s3 and not s3.startswith('$') else None, 'separate': bool(m.get('hasAwsSeparateDownloads')),
                     'product': p, 'cargo': by_name.get(name)}
    for k in out.values():
        k['slug'] = 'kitbash_' + re.sub(r'[^a-z0-9]+', '_', re.sub(r'^kb3d_', '', k['kit'].lower())).strip('_')
        k['version'] = (k['cargo'] or {}).get('version') or ''
    return list(out.values()), actions


def strings(o):
    if isinstance(o, str):
        yield o
    elif isinstance(o, (list, dict)):
        for v in (o.values() if isinstance(o, dict) else o):
            yield from strings(v)


def links(k, actions, dcc, resolution):
    """The download links for a kit: what the "Download Full Kit" button gets. Only https links on Amazon are kept,
    as the site itself does."""
    if k['legacy'] and not k['renderers']:
        if not k['s3'] or 'getLegacyKitDownloadLink' not in actions:
            raise RuntimeError('the site offers no download for this kit')
        action, arg = actions['getLegacyKitDownloadLink'], {'s3FileName': k['s3']}
    else:
        if k['legacy'] and not k['separate']:
            resolution, pref = '4K PNGs', 'Assets'
        else:
            pref = 'All files'
        action, arg = actions['getKitLink'], {'kitName': k['kit'], 'dcc': dcc, 'renderEngine': 'Native', 'resolution': resolution, 'downloadPreference': pref}
    text = call('/settings/kits', json.dumps([arg]).encode(), {'Next-Action': action, 'Accept': 'text/x-component',
                                                             'Content-Type': 'text/plain;charset=UTF-8', 'Origin': HOST})
    found, error = [], None
    for line in text.splitlines():
        try:
            row = json.loads(line.split(':', 1)[1])
        except (IndexError, ValueError):
            continue
        if isinstance(row, dict) and row.get('serverError'):
            error = str(row['serverError'])[:200]
        for s in strings(row):
            u = urllib.parse.urlparse(s)
            if u.scheme == 'https' and (u.hostname or '').endswith('.amazonaws.com'):
                found.append(s)
    if not found:
        raise RuntimeError(error or 'the site gave no download link (is this format offered for the kit?)')
    return found


def fetch(url, dest, limit=DOWNLOAD_MAX, fits=None):
    """Streams one file to dest; its size, and its MD5 where Amazon's ETag is one, must match. No more than limit
    bytes: refused at once when Amazon states more, stopped there when it states nothing. fits(stated size) is asked
    before the body is read and raises when there is no room for the file."""
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    over = f'the kit comes to more than the {gb(DOWNLOAD_MAX)} a kit may download'
    for attempt in range(3):
        try:
            h = hashlib.md5()
            with sync_safe.urlopen(urllib.request.Request(url, headers={'User-Agent': UA}), timeout=120) as r, open(dest + '.part', 'wb') as f:
                size, etag = int(r.headers.get('Content-Length') or 0), (r.headers.get('ETag') or '').strip('"')
                if size > limit:
                    raise Refused(over)
                if fits:
                    fits(size)
                copy_capped(r, f, limit, over, h.update)
            if size and os.path.getsize(dest + '.part') != size:
                raise RuntimeError('the download is cut short')
            if re.fullmatch(r'[0-9a-f]{32}', etag) and h.hexdigest() != etag:
                raise RuntimeError('MD5 does not match what Amazon gives')
            os.replace(dest + '.part', dest)
            return os.path.getsize(dest)
        except Exception as e:
            if os.path.exists(dest + '.part'):
                os.remove(dest + '.part')
            if attempt == 2 or isinstance(e, Refused):  # over a limit or no room: the same again at another try
                raise RuntimeError(f'{os.path.basename(dest)}: {e}')
            time.sleep(5 * (attempt + 1))


def unpack_unreal(archive, content, budget):
    """A kit's Unreal zip into <content>: whatever lies under its Content folder (or the whole zip when it has none).
    Entries that would land outside are refused; files are streamed one at a time, within the kit's budget (a zip
    that says it holds more is refused before anything is written, as is one there is no room for)."""
    root, name = os.path.realpath(content), os.path.basename(archive)
    with zipfile.ZipFile(archive) as z:
        names = [i for i in z.infolist() if not i.is_dir()]
        has_content = any('/Content/' in '/' + i.filename for i in names)
        wanted = []
        for i in names:
            rel = i.filename.replace('\\', '/')
            if has_content:
                if '/Content/' not in '/' + rel:
                    continue
                rel = ('/' + rel).split('/Content/', 1)[1]
            wanted.append((i, rel))
        budget.declared(name, [i.file_size for i, _ in wanted])
        os.makedirs(content, exist_ok=True)
        need_space([(content, sum(i.file_size for i, _ in wanted))], name)
        for i, rel in wanted:
            to = os.path.realpath(os.path.join(content, rel))
            if not to.startswith(root + os.sep):
                raise RuntimeError(f'{name}: an entry points outside the pack')
            os.makedirs(os.path.dirname(to), exist_ok=True)
            with z.open(i) as src, open(to, 'wb') as dst:
                budget.copy(src, dst, name)


def plan(all_kits, packs):
    out = {'new': [], 'updated': [], 'same': []}
    for k in all_kits:
        row = {'title': k['title'], 'slug': k['slug'], 'kit': k['kit'], 'build': k['version']}
        rp = os.path.join(packs, k['slug'], 'kitbash.json')
        if not os.path.exists(rp):
            out['new'].append(row)
            continue
        had = json.load(open(rp)).get('version') or ''
        out['updated' if k['version'] and had != k['version'] else 'same'].append(dict(row, had=had))
    return out


def picture(url, dest):
    """Pictures only from https on the hosts the site uses for them."""
    u = urllib.parse.urlparse(url or '')
    if u.scheme != 'https' or not re.search(r'(^|\.)(shopify\.com|cloudfront\.net)$', u.hostname or ''):
        return False
    try:
        with sync_safe.urlopen(urllib.request.Request(url, headers={'User-Agent': UA}), timeout=30) as r, open(dest, 'wb') as f:
            copy_capped(r, f, PICTURE_MAX, 'too large for a picture')
        return True
    except Exception:
        with contextlib.suppress(OSError):
            os.remove(dest)  # no half picture
        return False


def store_page(k, index):
    d = os.path.join(index, k['slug'])
    if os.path.exists(os.path.join(d, 'pack.json')):
        return
    os.makedirs(os.path.join(d, 'gallery'), exist_ok=True)
    p, c = k['product'] or {}, k['cargo'] or {}
    images = [i.get('url') for i in p.get('images') or []] or [c.get('posterImageUrl')]
    cover = 'cover.jpg' if images and picture(images[0], os.path.join(d, 'cover.jpg')) else None
    gallery = [f'gallery/{n:02d}.jpg' for n, u in enumerate(images[1:13], 1) if picture(u, os.path.join(d, f'gallery/{n:02d}.jpg'))]
    genre = (p.get('metafields') or {}).get('genre')
    write_json(os.path.join(d, 'pack.json'), {
        'title': k['title'], 'seller': 'KitBash3D', 'category': p.get('productType') or c.get('kitType') or 'KitBash3D',
        'tags': ['KitBash3D'] + ([genre] if genre else []),
        'licence': 'KitBash3D EULA, the tier you bought (Individual: one person, no sharing); no redistribution',
        'url': f"https://kitbash3d.com/products/{p['handle']}" if p.get('handle') else HOST, 'description': (p.get('description') or c.get('description') or '')[:900],
        'cover': cover, 'gallery': gallery, 'source': 'KitBash3D'})


def spots(root):
    """For each form a kit is kept in: (where it lives, where its new copy is put together, where the old copy waits
    during the swap). For a raw download the last two lie beside raw/, not in it: the indexer reads all of raw/."""
    return {'unreal': tuple(os.path.join(root, 'unreal' + x) for x in ('', '.new', ASIDE)),
            **{kind: (os.path.join(root, 'raw', kind), os.path.join(root, f'raw-{kind}.new'), os.path.join(root, f'raw-{kind}{ASIDE}'))
               for kind in ('fbx', 'other')}}


def download(k, actions, packs, index, dcc, resolution):
    """One kit: its zips to the staging folder, the new copy put together beside the old one and checked, then
    swapped in (the old copy is moved aside, the new one moved in, and only then the old one deleted)."""
    root = os.path.join(packs, k['slug'])
    stage = os.path.join(STAGE, k['slug'])
    unreal = 'Unreal' in dcc and not (k['legacy'] and not k['renderers'])
    live, new, old = spots(root)['unreal' if unreal else 'fbx' if 'FBX' in dcc else 'other']
    recover(live, old)  # an earlier run cut off in the middle of its swap
    files, got = [], 0

    def fits(size):  # what Amazon states for a file, before its body is read: room for it here and in the library
        need_space([(stage, size), (packs, got + size)], k['title'])
    try:
        os.makedirs(stage, exist_ok=True)
        for url in links(k, actions, dcc, resolution):
            name = re.sub(r'[^A-Za-z0-9._ -]+', '', os.path.basename(urllib.parse.unquote(urllib.parse.urlparse(url).path))) or 'kit.zip'
            size = fetch(url, os.path.join(stage, name), DOWNLOAD_MAX - got, fits)
            got += size
            log(f'  {name} ({size / 1e6:.0f} MB)')
            files.append({'name': name, 'bytes': size})
        if os.path.lexists(new):
            shutil.rmtree(new)  # left by a run that was cut off
        budget = Budget(UNPACK_TOTAL, UNPACK_ENTRY, UNPACK_ENTRIES)
        if unreal:
            for f in files:
                unpack_unreal(os.path.join(stage, f['name']), os.path.join(new, 'Content'), budget)
        else:
            os.makedirs(new)
            for f in files:  # kept as zips; the indexer unpacks them again
                if zipfile.is_zipfile(os.path.join(stage, f['name'])):
                    with zipfile.ZipFile(os.path.join(stage, f['name'])) as z:
                        budget.declared(f['name'], [i.file_size for i in z.infolist()])  # before reading all of it
                        if z.testzip():
                            raise RuntimeError(f"{f['name']}: the zip is damaged")
                shutil.move(os.path.join(stage, f['name']), os.path.join(new, f['name']))
            os.makedirs(os.path.dirname(live), exist_ok=True)
        # with the new files in, what the safety scan said of the old ones goes at once
        swap_in(new, live, old, log, then=lambda: unchecked(index, k['slug']))
    except BaseException:
        shutil.rmtree(new, ignore_errors=True)
        with contextlib.suppress(OSError):
            os.rmdir(root)  # only when empty: a new kit that did not arrive leaves no folder in the library
        raise
    finally:
        shutil.rmtree(stage, ignore_errors=True)
    write_json(os.path.join(root, 'kitbash.json'),  # written last: a pack with it is whole
               {'kit': k['kit'], 'title': k['title'], 'version': k['version'], 'dcc': dcc, 'resolution': resolution, 'files': files})
    try:
        store_page(k, index)
    except Exception as e:  # the kit itself is in, and is indexed
        log(f"  no page for {k['title']}: {e}")


def main(args=None):
    args = sys.argv[1:] if args is None else args
    if args[:1] == ['--self-check']:
        return _check()

    def opt(name, default=None):
        return args[args.index(name) + 1] if name in args else default
    if args[:1] == ['login'] and args[1:2] in (['--firefox'], ['-']):
        s = firefox_session() if args[1] == '--firefox' else sys.stdin.read().strip()
        got = json.loads(call('/api/access', cookie=s))
        store_session(s)
        print(f"signed in: {len(got.get('purchased_kit_slugs', []))} bought kits")
        return
    if not args or args[0] != 'sync' or not opt('--packs') or not opt('--index'):
        sys.exit(__doc__)
    packs, index = opt('--packs'), opt('--index')
    dcc, resolution = opt('--dcc', 'Unreal (5.1 and earlier)'), opt('--resolution', '2k UAsset')
    downloading, failed_to = '--download' in args, opt('--failed')
    if downloading and failed_to and os.path.exists(failed_to):
        os.remove(failed_to)  # an earlier run's report is not this run's, should this one stop before it writes its own
    all_kits, actions = kits()
    if '--only' in args:
        only = {a.lower() for a in args[args.index('--only') + 1:] if not a.startswith('--')}
        all_kits = [k for k in all_kits if k['kit'].lower() in only or k['slug'] in only]
    p = without_removed(plan(all_kits, packs), packs, log)
    log(f"{len(p['new'])} new, {len(p['updated'])} updated, {len(p['same'])} up to date")
    for r in p['new']:
        log(f"  new: {r['title']} ({r['kit']})")
    for r in p['updated']:
        log(f"  updated: {r['title']} ({r['had']} -> {r['build']})")
    if opt('--plan'):
        write_json(opt('--plan'), p)
    if not downloading:
        return
    by = {k['slug']: k for k in all_kits}

    def tidy():  # in the kits that need nothing now: an old copy an earlier run could not delete, or did not put back
        for r in p['same']:
            for live, _, old in spots(os.path.join(packs, r['slug'])).values():
                with contextlib.suppress(OSError):
                    recover(live, old)
    changed, failed, stop = download_each(p['new'] + p['updated'], packs, 'KitBash3D sync',
                                          lambda row: download(by[row['slug']], actions, packs, index, dcc, resolution), log, tidy)
    if opt('--changed'):
        open(opt('--changed'), 'w').write(''.join(c + '\n' for c in changed))
    if failed_to:
        write_json(failed_to, failed)
    if stop:  # the session ran out at one of the kits (call): what arrived before it is written down above
        log(f'SYNC STOPPED {len(changed)} downloaded, {len(failed)} not')
        raise stop
    log(f'SYNC DONE {len(changed)} downloaded, {len(failed)} failed')


def _check():
    """A made-up library and a made-up site: a kit is downloaded, unpacked and swapped in as for real, except for
    what fetches (the kits page, the download links, the files themselves)."""
    import io
    from sync_safe import SPACE_MARGIN, failing, failing_write, other_writer, patched, scratch
    me = sys.modules[__name__]
    site_files, asked, given, said, direct = {}, [], [], [], []
    real_links = links

    def zipped(entries, damage=False):
        b = io.BytesIO()
        with zipfile.ZipFile(b, 'w', zipfile.ZIP_STORED) as z:
            for name, data in entries.items():
                z.writestr(name, data)
        return b.getvalue().replace(b'DATA', b'DATO', 1) if damage else b.getvalue()

    class Answer(io.BytesIO):
        def __init__(self, body, stated=True):
            super().__init__(body)
            self.headers = {'ETag': f'"{hashlib.md5(body).hexdigest()}"', **({'Content-Length': str(len(body))} if stated else {})}
            self.taken = 0

        def read(self, n=-1):
            got = super().read(n)
            self.taken += len(got)
            return got

    def answer(req, timeout=60):
        asked.append(req)
        body, stated = site_files[req.full_url]  # a picture, or anything else that is not there: KeyError, as a 404 would be
        given.append(Answer(body, stated))
        return given[-1]

    def kit(name, version):
        return {'kit': f'kb3d_{name}', 'title': name.title(), 'slug': f'kitbash_{name}', 'version': version, 'legacy': False, 'renderers': {},
                's3': None, 'separate': False, 'product': {'images': [{'url': 'https://cdn.shopify.com/cover.jpg'}]}, 'cargo': {}}

    # the session goes through the opener that keeps it away from other hosts (the rule itself: sync_safe.py's check)
    with patched(sync_safe, urlopen=lambda req, timeout=60: asked.append(req) or io.BytesIO(b'ok')):
        assert call('/api/access', cookie='accessToken=x') == 'ok'
    assert asked[0].full_url == HOST + '/api/access' and asked[0].get_header('Cookie') == 'accessToken=x'

    with scratch('kitbash-sync-check') as d:
        packs, index, stage = (os.path.join(d, n) for n in ('packs', 'index', 'staging'))
        os.makedirs(packs)
        report, changed_to = os.path.join(d, 'failed.json'), os.path.join(d, 'changed.txt')
        all_kits = [kit('alpha', 'v1')]
        url = 'https://kits.s3.amazonaws.com/Alpha_Unreal.zip?signature=1'
        second, fbx = 'https://kits.s3.amazonaws.com/Alpha_More.zip?signature=1', 'https://kits.s3.amazonaws.com/Beta_FBX.zip?signature=1'
        pack = os.path.join(packs, 'kitbash_alpha')

        def serve(text, stated=True, **more):
            site_files[url] = (zipped({'KB3D_Alpha/Content/Kit/a.uasset': text, 'KB3D_Alpha/Readme.txt': 'not part of the pack', **more}), stated)

        def run(*more):
            """sync --download on the made-up library -> (the failure report, the changed folders)"""
            del asked[:], said[:]
            main(['sync', '--packs', packs, '--index', index, '--download', '--failed', report, '--changed', changed_to, *more])
            assert not os.path.exists(os.path.join(packs, '.shelf-lock')) and os.listdir(stage) == []
            return json.load(open(report)), open(changed_to).read().split()

        def state():
            """What the kit is now: its version, its file, and what lies in its folder."""
            f = os.path.join(pack, 'unreal', 'Content', 'Kit', 'a.uasset')
            return (json.load(open(os.path.join(pack, 'kitbash.json')))['version'], open(f).read() if os.path.exists(f) else None,
                    sorted(os.path.join(r, n)[len(pack) + 1:].replace(os.sep, '/') for r, _, fs in os.walk(pack) for n in fs))
        whole = ['kitbash.json', 'unreal/Content/Kit/a.uasset']

        verdict = os.path.join(index, 'kitbash_alpha', 'safety.json')

        def scanned():
            open(verdict, 'w').write('{"level": "ok", "complete": true, "findings": []}')

        def refused(word, old=('v1', 'one', whole)):
            failed, changed = run()
            assert len(failed) == 1 and failed[0]['title'] == 'Alpha' and failed[0]['slug'] == 'kitbash_alpha' and word in failed[0]['error'], (word, failed)
            assert changed == [] and state() == old, (word, state())
            # the safety verdict stands while the kit holds the files that were scanned, and is gone once it does not
            assert os.path.exists(verdict) == (old[1] != 'two'), (word, old)

        def made_up_links(k, actions, dcc, resolution):
            return [fbx] if 'FBX' in dcc else [u for u in (url, second) if u in site_files]

        with patched(me, kits=lambda: (all_kits, {'getKitLink': 'id'}), links=made_up_links, STAGE=stage, log=lambda *a: said.append(' '.join(map(str, a)))), \
                patched(sync_safe, urlopen=answer), patched(urllib.request, urlopen=lambda *a, **k: direct.append(a)):
            # a kit that does not fit, is over a limit or is damaged fails alone, is reported, and leaves nothing behind
            serve('one')
            with patched(sync_safe, free=lambda folder: SPACE_MARGIN + 10):
                failed, changed = run()
            assert failed[0]['error'].startswith('Alpha_Unreal.zip: not enough space for Alpha') and changed == [] and os.listdir(packs) == [], failed
            assert given[-1].taken == 0  # refused on what Amazon states, before the file is read
            # a new kit: only what lies under Content, the page in the index, the files written whole
            failed, changed = run()
            assert failed == [] and changed == ['kitbash_alpha'] and state() == ('v1', 'one', whole), (failed, state())
            assert json.load(open(os.path.join(index, 'kitbash_alpha', 'pack.json')))['seller'] == 'KitBash3D'
            assert run() == ([], [])  # up to date: nothing to do, and an empty report
            scanned()  # (the kit was indexed and scanned since)

            # an update, refused: more than a kit may download (stated by Amazon, or only seen while it comes)
            all_kits[0] = kit('alpha', 'v2')
            for stated in (True, False):
                serve('two', stated)
                with patched(me, DOWNLOAD_MAX=len(site_files[url][0]) - 1):
                    refused('a kit may download')
                assert (given[-1].taken == 0) == stated
            # more than it may unpack to: in one file, in all, in the number of files
            for limit, word in (({'UNPACK_ENTRY': 49}, 'a file in it'), ({'UNPACK_TOTAL': 52}, 'in all'), ({'UNPACK_ENTRIES': 1}, 'more than 1 files')):
                serve('two', **{'KB3D_Alpha/Content/Kit/big.uasset': 'x' * 50})
                with patched(me, **limit):
                    refused(word)
            # two zips that are each within the limit, and over it together
            site_files[second] = (zipped({'KB3D_Alpha/Content/Kit/b.uasset': 'x' * 30}), True)
            serve('two', **{'KB3D_Alpha/Content/Kit/c.uasset': 'x' * 30})
            with patched(me, UNPACK_TOTAL=52):
                refused('Alpha_More.zip: unpacks to more than')
            del site_files[second]
            # no room in the library for what the zip unpacks to
            serve('two')
            with patched(sync_safe, free=lambda folder: SPACE_MARGIN + 2 if 'unreal.new' in folder else 10 ** 12):
                refused('not enough space for Alpha_Unreal.zip')
            # an entry that points outside the pack
            serve('two', **{'KB3D_Alpha/Content/../../../../escaped.txt': 'out'})
            refused('points outside the pack')
            assert not [f for r, _, fs in os.walk(d) for f in fs if f == 'escaped.txt']
            # the swap fails: moving the old copy aside, then moving the new one in
            serve('two')
            for step in ('aside', 'in'):
                with failing(step):
                    refused(step)
            # the old copy could not even be put back (or the run was killed there): the next run does that first,
            # also when its own download then comes to nothing
            with failing('back'):
                refused('back', ('v1', None, ['kitbash.json', 'unreal.swap-old/Content/Kit/a.uasset']))
            with patched(sync_safe, free=lambda folder: 0):
                refused('not enough space')
            # kitbash.json is written whole: when the last step of that fails, the one from before is still there and
            # no half one beside it. The new files are in by then and it still names the old version, so the next
            # run takes the update again
            with failing_write('kitbash.json'):
                refused('writing kitbash.json', ('v1', 'two', whole))
            scanned()
            # the old copy cannot be deleted: the new one is in, which is not a failure; the next run deletes it
            with failing('delete'):
                failed, changed = run()
            assert failed == [] and changed == ['kitbash_alpha'] and state() == ('v2', 'two', sorted(whole + ['unreal.swap-old/Content/Kit/a.uasset'])), state()
            assert not os.path.exists(verdict)
            scanned()  # ... and a run that brings nothing leaves a verdict alone
            assert run() == ([], []) and state() == ('v2', 'two', whole) and os.path.exists(verdict)

            # kept as zips (any other --dcc): the same swap, and a damaged zip does not take a good one's place
            all_kits[:] = [kit('beta', 'v1')]
            raw = os.path.join(packs, 'kitbash_beta', 'raw', 'fbx', 'Beta_FBX.zip')
            site_files[fbx] = (zipped({'a.fbx': 'DATA one'}), True)
            assert run('--dcc', 'FBX + OBJ') == ([], ['kitbash_beta']) and zipfile.ZipFile(raw).read('a.fbx') == b'DATA one'
            all_kits[:] = [kit('beta', 'v2')]
            site_files[fbx] = (zipped({'a.fbx': 'DATA two'}, damage=True), True)
            failed, changed = run('--dcc', 'FBX + OBJ')
            assert 'the zip is damaged' in failed[0]['error'] and zipfile.ZipFile(raw).read('a.fbx') == b'DATA one'
            site_files[fbx] = (zipped({'a.fbx': 'DATA two'}), True)
            with patched(me, UNPACK_ENTRY=len('DATA two') - 1):  # the limits hold for a kept zip as well, on what it states
                failed, changed = run('--dcc', 'FBX + OBJ')
            assert 'a file in it unpacks to more than' in failed[0]['error'] and zipfile.ZipFile(raw).read('a.fbx') == b'DATA one', failed
            with failing('in'):
                failed, changed = run('--dcc', 'FBX + OBJ')
            assert len(failed) == 1 and zipfile.ZipFile(raw).read('a.fbx') == b'DATA one'
            assert run('--dcc', 'FBX + OBJ') == ([], ['kitbash_beta']) and zipfile.ZipFile(raw).read('a.fbx') == b'DATA two'
            assert sorted(os.listdir(os.path.join(packs, 'kitbash_beta'))) == ['kitbash.json', 'raw']  # nothing beside raw/ stays

            # a kit's page in the index: a picture over the limit is not kept, and its pack.json is written whole
            cover = 'https://cdn.shopify.com/cover.jpg'
            site_files[cover] = (b'a picture', False)
            with patched(me, PICTURE_MAX=len(b'a picture') - 1):
                store_page(kit('eta', 'v1'), index)
            page = os.path.join(index, 'kitbash_eta')
            assert json.load(open(os.path.join(page, 'pack.json')))['cover'] is None and sorted(os.listdir(page)) == ['gallery', 'pack.json']
            with failing_write('pack.json'):
                try:
                    store_page(kit('theta', 'v1'), index)
                    raise AssertionError('must fail')
                except OSError:
                    pass
            assert sorted(os.listdir(os.path.join(index, 'kitbash_theta'))) == ['cover.jpg', 'gallery']  # no pack.json, whole or half
            del site_files[cover]

            # the site stops accepting the session in the middle of a run (the real links and call, on a 401): the kit
            # that arrived before is whole and in --changed, so that it gets indexed, the other two are in the
            # report, and the tool still exits with the site's refusal
            all_kits[:] = [kit('gamma', 'v1'), kit('delta', 'v1'), kit('epsilon', 'v1')]
            third = 'https://kits.s3.amazonaws.com/Gamma_Unreal.zip?signature=1'
            site_files[third] = (zipped({'KB3D_Gamma/Content/Kit/g.uasset': 'gamma'}), True)
            posts = []

            def site_answer(req, timeout=60):
                if req.full_url != PAGE:
                    return answer(req, timeout)
                posts.append(req)
                if len(posts) == 2:
                    raise urllib.error.HTTPError(PAGE, 401, 'Unauthorized', {}, io.BytesIO(b''))
                return io.BytesIO(('0:{"a":"$@1"}\n1:' + json.dumps({'url': third}) + '\n').encode())
            refusal = 'KitBash3D did not accept the session: open the site in the browser, then run login again'
            with patched(me, links=real_links, session=lambda: 'accessToken=made-up'), patched(sync_safe, urlopen=site_answer):
                try:
                    run()
                    raise AssertionError('must stop')
                except SystemExit as stop:
                    assert stop.code == refusal, stop.code
            assert [r.get_header('Cookie') for r in posts] == ['accessToken=made-up'] * 2
            assert open(changed_to).read().split() == ['kitbash_gamma'], open(changed_to).read()
            assert json.load(open(report)) == [{'title': 'Delta', 'slug': 'kitbash_delta', 'error': refusal},
                                               {'title': 'Epsilon', 'slug': 'kitbash_epsilon', 'error': 'not tried: ' + refusal}], open(report).read()
            assert open(os.path.join(packs, 'kitbash_gamma', 'unreal', 'Content', 'Kit', 'g.uasset')).read() == 'gamma'
            assert sorted(os.listdir(packs)) == ['kitbash_alpha', 'kitbash_beta', 'kitbash_gamma'] and os.listdir(stage) == []
            assert any(l.startswith('SYNC STOPPED 1 downloaded, 2 not') for l in said), said

            # someone else is writing to the library: exit code 3, and no report that could be taken for this run's
            all_kits[:] = [kit('beta', 'v3')]
            other_writer(packs)
            with contextlib.redirect_stdout(io.StringIO()) as out:
                try:
                    main(['sync', '--packs', packs, '--index', index, '--download', '--failed', report])
                    raise AssertionError('two writers')
                except SystemExit as stop:
                    assert stop.code == 3 and 'the library is in use' in out.getvalue() and not os.path.exists(report)
            assert direct == []  # nothing fetched around the opener that keeps the session at home
    print('kitbash_sync.py: ok')


if __name__ == '__main__':
    main()
