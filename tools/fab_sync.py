#!/usr/bin/env python3
"""Your Fab library through your Epic account, the way the Epic launcher (and legendary/Heroic) reach it.

    fab_sync.py login-url                 the page to sign in on (it ends on a page showing an authorizationCode)
    fab_sync.py login -                   trade the one-time code (read from stdin, never the command line, which other
                                          processes can read) for tokens, kept in the system keyring
    fab_sync.py whoami                    the signed-in account
    fab_sync.py library <out.json>        every library entry, written as JSON
    fab_sync.py logout
    fab_sync.py sync --packs <packs dir> [--index <index dir>] [--plan <out.json>] [--download] [--changed <out.txt>]
                     [--failed <out.json>] [--only <listing uid>...] [--engine 5.4]
        compares the library with the packs on disk: new (no pack yet), updated (the seller shipped a new build of the
        same artifact), up to date. --download fetches the new and updated ones (Epic chunk manifests, every file SHA1-
        checked) into <packs>/<slug>/unreal and writes the changed pack folders to --changed, for index_library --redo,
        and the packs that failed to --failed: a list of {"title", "slug", "error"}, empty when none did. An update
        takes the old copy's place only when it is whole, and a pack that does not fit on the disk fails alone. The
        exit code is 0 when the run went through, also with failed packs, and 3 when something else is writing to the
        library. When Epic refuses the sign-in in the middle of a run, --changed and --failed are still written (the
        packs not reached are in --failed) before the tool exits with that error. --engine takes, for a pack you do
        not have yet, the newest build that lists that Unreal version, else the newest one for an older Unreal (which
        the newer one can open), else as without it: the build for the newest Unreal. Needs legendary-gl and requests
        (tools/requirements.txt).
    fab_sync.py --self-check              checks the above on a made-up library, without the network

Tokens are kept with secret-tool (service asset-shelf, account epic); without it, in ~/.config/asset-shelf/epic.json
readable only by you. The access token is refreshed with the refresh token when it has under ten minutes left.
These are Epic's launcher endpoints: undocumented, used by the community launchers for years, and they may change.
"""
import base64, collections, concurrent.futures as cf, contextlib, datetime, hashlib, json, os, re, shutil, subprocess, sys, threading, time
import urllib.parse, urllib.request

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # run with -I: the tools' own folder is not on the path
import sync_safe
from removed import without_removed
from sync_safe import download_each, need_space, recover, swap_in, unchecked, write_json, write_whole

CLIENT_ID = '34a02cf8f4414e29b15921876da36f9a'      # launcherAppClient2: the public launcher client legendary uses
CLIENT_SECRET = 'daafbccc737745039dffe53d94fc76cf'
TOKEN_URL = 'https://account-public-service-prod03.ol.epicgames.com/account/api/oauth/token'
LOGIN_URL = 'https://www.epicgames.com/id/login?redirectUrl=' + urllib.parse.quote(
    f'https://www.epicgames.com/id/api/redirect?clientId={CLIENT_ID}&responseType=code')
UA = 'UELauncher/11.0.1-14907503+++Portal+Release-Live Windows/10.0.19041.1.256.64bit'
FILE = os.path.expanduser('~/.config/asset-shelf/epic.json')
STAGE = os.path.expanduser('~/.cache/asset-shelf/staging')  # the chunks of the pack being downloaded


def store(tokens):
    data = json.dumps(tokens)
    if shutil.which('secret-tool'):
        subprocess.run(['secret-tool', 'store', '--label', 'Asset Shelf: Epic account', 'service', 'asset-shelf', 'account', 'epic'],
                       input=data, text=True, check=True)
    else:
        os.makedirs(os.path.dirname(FILE), exist_ok=True)
        fd = os.open(FILE, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, 'w') as f:
            f.write(data)


def load():
    if shutil.which('secret-tool'):
        r = subprocess.run(['secret-tool', 'lookup', 'service', 'asset-shelf', 'account', 'epic'], capture_output=True, text=True)
        return json.loads(r.stdout) if r.stdout.strip() else None
    return json.load(open(FILE)) if os.path.exists(FILE) else None


def forget():
    if shutil.which('secret-tool'):
        subprocess.run(['secret-tool', 'clear', 'service', 'asset-shelf', 'account', 'epic'])
    if os.path.exists(FILE):
        os.remove(FILE)


def token_call(form):
    req = urllib.request.Request(TOKEN_URL, data=urllib.parse.urlencode(dict(form, token_type='eg1')).encode(), headers={
        'Authorization': 'Basic ' + base64.b64encode(f'{CLIENT_ID}:{CLIENT_SECRET}'.encode()).decode(),
        'Content-Type': 'application/x-www-form-urlencoded', 'User-Agent': UA})
    try:
        return json.load(sync_safe.urlopen(req, timeout=30))  # a redirect to another host goes without the sign-in headers
    except urllib.error.HTTPError as e:
        body = e.read().decode(errors='replace')
        try:
            msg = json.loads(body).get('errorMessage') or body
        except ValueError:
            msg = body
        sys.exit(f'Epic refused the sign-in ({e.code}): {msg[:300]}')


def session():
    """A valid access token and the account id, refreshing them when they are about to run out."""
    t = load()
    if not t:
        sys.exit('not signed in: run "fab_sync.py login-url", sign in, then "fab_sync.py login <code>"')
    left = datetime.datetime.fromisoformat(t['expires_at'].replace('Z', '+00:00')) - datetime.datetime.now(datetime.timezone.utc)
    if left.total_seconds() < 600:
        t = token_call({'grant_type': 'refresh_token', 'refresh_token': t['refresh_token']})
        store(t)
    return t['access_token'], t['account_id'], t.get('displayName', '')


def fab_get(url, token):
    req = urllib.request.Request(url, headers={'Authorization': f'bearer {token}', 'Accept': 'application/json', 'User-Agent': UA})
    return json.load(sync_safe.urlopen(req, timeout=60))


def library(token, account):
    items, cursor = [], None
    while True:
        url = f'https://www.fab.com/e/accounts/{account}/ue/library?count=100' + (f'&cursor={urllib.parse.quote(cursor)}' if cursor else '')
        page = fab_get(url, token)
        items += page.get('results') or []
        cursor = (page.get('cursors') or {}).get('next')
        print(f'library: {len(items)} entries', file=sys.stderr, flush=True)
        if not cursor:
            return items


def log(*a):
    print(time.strftime('%H:%M:%S'), *a, flush=True)


def fab_post(url, token, body):
    req = urllib.request.Request(url, data=json.dumps(body).encode(), headers={
        'Authorization': f'bearer {token}', 'Content-Type': 'application/json', 'Accept': 'application/json', 'User-Agent': UA})
    return json.load(sync_safe.urlopen(req, timeout=60))


def listing_of(entry):
    m = re.search(r'listings/([0-9a-f-]{36})', entry.get('url') or '')
    return m.group(1) if m else None


def newest_artifact(entry):
    def key(pv):
        vs = [tuple(int(x) for x in re.findall(r'\d+', e)) for e in pv.get('engineVersions') or []]
        return max(vs) if vs else ()
    pvs = entry.get('projectVersions') or []
    return max(pvs, key=key) if pvs else None


def artifact_for(entry, engine=None):
    """The build to take for a pack that is not on disk yet. Without an engine: the one for the newest Unreal. With
    one, as (5, 4): the newest build that lists it; else the build for the newest Unreal older than it (Unreal opens
    content saved by an older version, not by a newer one); else as without."""
    if engine:
        def versions(pv):  # 'UE_5.4' -> (5, 4); a name without two numbers in it says nothing
            found = (tuple(int(x) for x in re.findall(r'\d+', e))[:2] for e in pv.get('engineVersions') or [])
            return [v for v in found if len(v) == 2]
        pvs = entry.get('projectVersions') or []
        listed = [pv for pv in pvs if engine in versions(pv)]
        if listed:
            return max(listed, key=lambda pv: max(versions(pv)))
        older = [pv for pv in pvs if any(v < engine for v in versions(pv))]
        if older:
            return max(older, key=lambda pv: max(v for v in versions(pv) if v < engine))
    return newest_artifact(entry)


def slug_for(entry, artifact):
    base = re.sub(r'[^A-Za-z0-9]+', '_', re.sub(r'\(.*?\)', '', entry.get('title') or 'pack')).strip('_')[:60]
    return f"{base}_{hashlib.sha1((artifact or entry['assetId']).encode()).hexdigest()[:6]}"


def plan(entries, packs, engine=None):
    """Each library entry against the packs on disk (their pack.json: listing, app = artifact, build). A new row's
    "engines" are the Unreal versions its build covers."""
    local = {}
    for d in os.listdir(packs):
        pj = os.path.join(packs, d, 'pack.json')
        if os.path.exists(os.path.join(packs, d, 'unreal.manifest')) and os.path.exists(pj):
            try:
                j = json.load(open(pj))
            except ValueError:
                continue
            if j.get('listing'):
                local[j['listing']] = (d, j)
    out = {'new': [], 'updated': [], 'same': [], 'newer_engine': []}
    for e in entries:
        if e.get('source') == 'uem':
            continue  # Epic's own editor plugins from the old marketplace (Quixel Bridge, the Fab plugin): not assets
        lid = listing_of(e)
        have = local.get(lid)
        if not have:
            pv = artifact_for(e, engine)
            if pv:
                out['new'].append({'title': e['title'], 'listing': lid, 'asset': e['assetId'], 'namespace': e['assetNamespace'],
                                   'artifact': pv['artifactId'], 'build': (pv.get('buildVersions') or [{}])[0].get('buildVersion'),
                                   'slug': slug_for(e, pv['artifactId']), 'engines': pv.get('engineVersions') or []})
            continue
        slug, j = have
        same_art = next((pv for pv in e.get('projectVersions') or [] if pv['artifactId'] == j.get('app')), None)
        row = {'title': e['title'], 'listing': lid, 'asset': e['assetId'], 'namespace': e['assetNamespace'], 'slug': slug}
        if same_art:
            build = (same_art.get('buildVersions') or [{}])[0].get('buildVersion')
            row.update(artifact=same_art['artifactId'], build=build, had=j.get('build'))
            out['updated' if build and build != j.get('build') else 'same'].append(row)
        else:
            out['same'].append(row)
        top = newest_artifact(e)
        if top and top['artifactId'] != j.get('app'):
            out['newer_engine'].append(dict(row, artifact=top['artifactId'], engines=top.get('engineVersions')))
    return out


_http = threading.local()


def http_get(url):
    import requests
    if not hasattr(_http, 's'):
        _http.s = requests.Session()
        _http.s.headers['User-Agent'] = UA
    return _http.s.get(url, timeout=60)


def download(item, packs, token, stage_root, index=None):
    """Fetch one artifact: manifest from Fab, chunks to a local staging folder, files assembled and SHA1-checked into
    <packs>/<slug>/unreal.new, then swapped in (install). The pack's pack.json and unreal.manifest are written last.
    With index (the index folder), the pack loses the safety verdict of the files it held before as they go."""
    from legendary.models.chunk import Chunk
    from legendary.models.manifest import Manifest
    info = fab_post(f"https://www.fab.com/e/artifacts/{item['artifact']}/manifest", token,
                    {'item_id': item['asset'], 'namespace': item['namespace'], 'platform': 'Windows'})['downloadInfo'][0]
    raw = None
    for dp in info['distributionPoints']:
        r = http_get(dp['manifestUrl'])
        if r.ok:
            raw = r.content
            break
    if raw is None or hashlib.sha1(raw).hexdigest() != info.get('manifestHash', hashlib.sha1(raw).hexdigest()):
        raise RuntimeError('manifest could not be fetched or does not match its hash')
    if raw.lstrip()[:1] == b'{':  # builds made for old engine versions still ship the older JSON manifest
        from legendary.models.json_manifest import JSONManifest
        m = JSONManifest.read_all(raw)
    else:
        m = Manifest.read_all(raw)
    bases = [dp['manifestUrl'].split('?')[0].rsplit('/', 1)[0] for dp in info['distributionPoints']]
    need = {p.guid_num for fm in m.file_manifest_list.elements for p in fm.chunk_parts}
    chunks = [c for c in m.chunk_data_list.elements if c.guid_num in need]
    size = sum(fm.file_size for fm in m.file_manifest_list.elements)
    cdir = os.path.join(stage_root, item['slug'])

    def staged(c):
        return os.path.join(cdir, f'{c.guid_num:032x}.chunk')
    # before anything is fetched: room for the chunks in the staging folder and for the files in the library (an
    # update's old copy stays until the new one is in, so the new one needs its whole size). The staging folder is
    # asked only for the chunks still to come: the ones a run that was cut off left there are not fetched again, and
    # asking for their room a second time would refuse the pack at every later run on a disk they have filled
    missing = sum(not os.path.exists(staged(c)) for c in chunks)
    need_space(([(stage_root, size * 1.1 * missing / len(chunks))] if missing else []) + [(packs, size)], item['title'])
    os.makedirs(cdir, exist_ok=True)
    log(f"  {item['title']}: {size / 1e9:.2f} GB, {len(m.file_manifest_list.elements)} files, {len(chunks)} chunks")

    def fetch(c):
        dest = staged(c)
        if os.path.exists(dest):
            return 0
        for attempt in range(6):
            try:
                r = http_get(f'{bases[attempt % len(bases)]}/{c.path}')
                if r.ok:
                    open(dest + '.part', 'wb').write(r.content)
                    os.replace(dest + '.part', dest)
                    return len(r.content)
            except Exception:
                pass
            time.sleep(2 * (attempt + 1))
        raise RuntimeError(f'chunk {c.guid_str} could not be fetched')

    t0, got = time.time(), 0
    with cf.ThreadPoolExecutor(12) as ex:
        for i, n in enumerate(ex.map(fetch, chunks), 1):
            got += n
            if i % 1000 == 0 or i == len(chunks):
                log(f'  {i}/{len(chunks)} chunks, {got / 1e6 / max(1, time.time() - t0):.1f} MB/s')
    root = os.path.join(packs, item['slug'])
    fresh = os.path.join(root, 'unreal.new')
    if os.path.lexists(fresh):
        shutil.rmtree(fresh)  # left by a run that was cut off: the new copy holds this build's files and nothing else
    cache = collections.OrderedDict()

    def drop(nums):  # a damaged chunk left in the staging folder would fail this pack at every later run as well
        for num in nums:
            with contextlib.suppress(OSError):
                os.remove(os.path.join(cdir, f'{num:032x}.chunk'))

    def chunk(num):
        if num not in cache:
            try:
                cache[num] = Chunk.read_buffer(open(os.path.join(cdir, f'{num:032x}.chunk'), 'rb').read()).data
            except Exception:
                drop([num])
                raise
            if len(cache) > 48:  # decompressed chunks are ~1 MB: assembly holds ~50 MB at most
                cache.popitem(last=False)
        cache.move_to_end(num)
        return cache[num]

    for fm in m.file_manifest_list.elements:
        out = os.path.realpath(os.path.join(fresh, fm.filename))
        if not out.startswith(os.path.realpath(fresh) + os.sep):
            raise RuntimeError(f'manifest file outside the pack: {fm.filename}')
        os.makedirs(os.path.dirname(out), exist_ok=True)
        h = hashlib.sha1()
        with open(out, 'wb') as f:
            for p in fm.chunk_parts:
                piece = chunk(p.guid_num)[p.offset:p.offset + p.size]
                f.write(piece)
                h.update(piece)
        if fm.sha_hash and any(fm.sha_hash) and h.digest() != fm.sha_hash:
            drop(p.guid_num for p in fm.chunk_parts)
            raise RuntimeError(f'{fm.filename} failed its SHA1 check')
    install(root, fresh, raw, {'listing': item['listing'], 'title': item['title'], 'app': item['artifact'], 'build': m.meta.build_version,
                               'bytes': size, 'files': len(m.file_manifest_list.elements)}, index)
    shutil.rmtree(cdir, ignore_errors=True)  # the pack is in: chunks that stay behind do not make it a failed one
    log(f"  {item['title']}: done in {time.time() - t0:.0f}s")


def install(root, fresh, raw, pack, index=None):
    """The new copy, complete and checked, becomes the pack: the old unreal folder is moved aside, the new one moved
    in, and only then the old one deleted, so a failure on the way leaves a whole pack. Then the manifest it came
    from and pack.json, each written whole; pack.json last, so a pack whose pack.json names a build has that build.
    As soon as the new files are in, what the safety scan said of the old ones is taken away (index: the index
    folder): a sync with no index run behind it would leave the pack "checked" on files it no longer holds."""
    swap_in(fresh, os.path.join(root, 'unreal'), log=log, then=lambda: unchecked(index, os.path.basename(root)))
    write_whole(os.path.join(root, 'unreal.manifest'), raw)
    write_json(os.path.join(root, 'pack.json'), pack)


def store_page(item, index_root):
    """index/<slug>/pack.json from the public listing (title, seller, category, tags, url, description, cover, up to
    12 pictures), for the Packs view. No login: the same data anyone sees on the listing page."""
    d = os.path.join(index_root, item['slug'])
    os.makedirs(os.path.join(d, 'gallery'), exist_ok=True)
    try:
        listing = json.loads(http_get(f"https://www.fab.com/i/listings/{item['listing']}").content)
    except Exception as e:
        log(f"  no store page for {item['title']}: {e}")
        listing = {}

    def pick(images, want):
        imgs = [i for i in images or [] if i.get('url')]
        big = [i for i in imgs if i.get('width', 0) >= want]
        return (min(big, key=lambda i: i['width']) if big else max(imgs, key=lambda i: i.get('width', 0))) if imgs else None

    def save(url, rel):
        r = http_get(url)
        if r.ok:
            open(os.path.join(d, rel), 'wb').write(r.content)
            return rel
        return None

    cover = pick(((listing.get('thumbnails') or [{}])[0]).get('images'), 640)
    gallery = [g for i, m in enumerate((listing.get('medias') or [])[:12])
               if (im := pick(m.get('images'), 1280)) and (g := save(im['url'], f'gallery/{i + 1:02d}.jpg'))]
    text = re.sub(r'\s+', ' ', re.sub(r'<[^>]+>', ' ', listing.get('description') or '')).strip()[:900]
    write_json(os.path.join(d, 'pack.json'), {
        'title': item['title'], 'seller': (listing.get('user') or {}).get('sellerName', ''),
        'category': ((listing.get('category') or {}).get('path') or ''), 'tags': [t.get('name') for t in listing.get('tags') or [] if t.get('name')],
        'licence': '', 'url': f"https://www.fab.com/listings/{item['listing']}", 'acquired': '', 'description': text,
        'cover': save(cover['url'], 'cover.jpg') if cover else None, 'gallery': gallery})


def sync(args):
    def opt(name, default=None):
        return args[args.index(name) + 1] if name in args else default
    packs = opt('--packs')
    if not packs:
        sys.exit('sync needs --packs <packs dir>')
    engine = opt('--engine')
    if engine is not None:
        if not re.fullmatch(r'\d+\.\d+', engine):
            sys.exit('--engine takes an Unreal version such as 5.4')
        engine = tuple(int(x) for x in engine.split('.'))
    downloading, failed_to = '--download' in args, opt('--failed')
    if downloading and failed_to and os.path.exists(failed_to):
        os.remove(failed_to)  # an earlier run's report is not this run's, should this one stop before it writes its own
    token, account, name = session()
    log(f'signed in as {name}; reading the library')
    p = without_removed(plan(library(token, account), packs, engine), packs, log)
    only = {a for i, a in enumerate(args) if i and args[i - 1] == '--only'}
    if only:
        p = {k: [r for r in v if r['listing'] in only] for k, v in p.items()}
    log(f"{len(p['new'])} new, {len(p['updated'])} updated, {len(p['same'])} up to date, "
        f"{len(p['newer_engine'])} with a build for a newer engine")
    for r in p['new'][:20]:
        log(f"  new: {r['title']}" + (f" ({', '.join(r['engines']) or 'no Unreal version given'})" if engine else ''))
    for r in p['updated'][:20]:
        log(f"  updated: {r['title']} ({r.get('had')} -> {r.get('build')})")
    if opt('--plan'):
        write_json(opt('--plan'), p)
    if not downloading:
        return
    os.makedirs(STAGE, exist_ok=True)

    def one(item):
        root = os.path.join(packs, item['slug'])
        recover(os.path.join(root, 'unreal'))  # an earlier run cut off in the middle of its swap
        try:
            download(item, packs, session()[0], STAGE, opt('--index'))
        except BaseException:
            shutil.rmtree(os.path.join(root, 'unreal.new'), ignore_errors=True)
            with contextlib.suppress(OSError):
                os.rmdir(root)  # only when empty: a new pack that did not arrive leaves no folder in the library
            raise
        if opt('--index'):
            try:
                store_page(item, opt('--index'))
            except Exception as e:  # the pack itself is in, and is indexed
                log(f"  no store page for {item['title']}: {e}")

    def tidy():  # in the packs that need nothing now: an old copy an earlier run could not delete, or did not put back
        for r in p['same']:
            with contextlib.suppress(OSError):
                recover(os.path.join(packs, r['slug'], 'unreal'))
    changed, failed, stop = download_each(p['new'] + p['updated'], packs, 'Fab sync', one, log, tidy)
    if opt('--changed'):
        open(opt('--changed'), 'w').write(''.join(c + '\n' for c in changed))
    if failed_to:
        write_json(failed_to, failed)
    if stop:  # the sign-in was refused at one of the packs (session): what arrived before it is written down above
        log(f'SYNC STOPPED {len(changed)} downloaded, {len(failed)} not')
        raise stop
    log(f'SYNC DONE {len(changed)} downloaded, {len(failed)} failed')


def _check():
    """A made-up library and a made-up Fab: the plan and the download run as they do for real, except for what
    fetches (the sign-in, the library, the manifest and the chunks) and for legendary's two readers."""
    import io, types
    from sync_safe import SPACE_MARGIN, failing, failing_write, other_writer, patched, scratch
    me = sys.modules[__name__]

    # what carries the sign-in goes out through the opener that keeps it with its host (the rule itself: sync_safe.py's
    # check), never through urllib's own
    sent, direct = [], []
    with patched(sync_safe, urlopen=lambda req, timeout=60: sent.append(req) or io.BytesIO(b'{"ok": 1}')), \
            patched(urllib.request, urlopen=lambda *a, **k: direct.append(a) or io.BytesIO(b'{"ok": 1}')):
        assert fab_get('https://www.fab.com/e/x', 'made-up') == fab_post('https://www.fab.com/e/y', 'made-up', {}) == {'ok': 1}
        assert token_call({'grant_type': 'refresh_token', 'refresh_token': 'made-up'}) == {'ok': 1}
    assert direct == [] and [r.get_header('Authorization').split()[0] for r in sent] == ['bearer', 'bearer', 'Basic'], (direct, sent)

    def entry(title, lid, builds):
        versions = [{'artifactId': a, 'engineVersions': ev, 'buildVersions': [{'buildVersion': b}]} for a, ev, b in builds]
        return {'title': title, 'url': f'https://www.fab.com/listings/{lid * 8}-{lid * 4}-{lid * 4}-{lid * 4}-{lid * 12}', 'assetId': 'asset-' + title,
                'assetNamespace': 'ns', 'projectVersions': versions}

    # which build --engine takes
    e = entry('Alpha', '1', [('r427', ['UE_4.27'], 'b1'), ('r53', ['UE_5.2', 'UE_5.3', 'UE_5.4'], 'b1'), ('r54', ['UE_5.4', 'UE_5.5'], 'b1'),
                             ('r59', ['UE_5.9'], 'b1'), ('r510', ['UE_5.10'], 'b1')])
    took = {v: artifact_for(e, v)['artifactId'] for v in (None, (5, 4), (5, 5), (5, 3), (5, 10), (5, 8), (5, 1), (5, 0), (4, 27), (4, 26), (6, 0))}
    assert took == {None: 'r510',                      # as before: the newest Unreal (5.10 is newer than 5.9)
                    (5, 4): 'r54', (5, 5): 'r54',      # the newest build that lists it
                    (5, 3): 'r53', (5, 10): 'r510', (4, 27): 'r427',
                    (5, 8): 'r54', (6, 0): 'r510',     # none lists it: the newest build for an older Unreal
                    (5, 1): 'r427', (5, 0): 'r427',
                    (4, 26): 'r510'}, took             # nothing older either: as before
    assert artifact_for(entry('Bare', '9', [('x', [], 'b1'), ('y', None, 'b1')]), (5, 4))['artifactId'] == 'x'
    assert artifact_for(entry('Odd', '9', [('x', ['UE_5'], 'b1'), ('y', ['later'], 'b1'), ('z', ['UE_5.6'], 'b1')]), (5, 4))['artifactId'] == 'z'
    assert artifact_for(entry('None', '9', []), (5, 4)) is None

    # a made-up Fab: artifact -> its build and files; one chunk a file
    fab = {'r54': ('b1', {'Content/Alpha/a.uasset': b'alpha one'}), 'r510': ('b1', {'Content/Alpha/a.uasset': b'alpha for 5.10'}),
           't1': ('b1', {'Content/Beta/t.uasset': b'beta'})}
    broken, fetched, said, pages = {}, [], [], {}

    def manifest_of(raw):
        art, (build, files) = raw[1:].decode(), fab[raw[1:].decode()]
        ns = types.SimpleNamespace
        return ns(meta=ns(build_version=build),
                  file_manifest_list=ns(elements=[ns(filename=f, file_size=len(b), sha_hash=hashlib.sha1(b).digest(),
                                                     chunk_parts=[ns(guid_num=n, offset=0, size=len(b))]) for n, (f, b) in enumerate(files.items(), 1)]),
                  chunk_data_list=ns(elements=[ns(guid_num=n, guid_str=f'{art}-{n}', path=f'{n}.chunk') for n in range(1, len(files) + 1)]))

    def post(url, token, body):
        art = url.split('/')[-2]
        return {'downloadInfo': [{'manifestHash': hashlib.sha1(b'M' + art.encode()).hexdigest(),
                                  'distributionPoints': [{'manifestUrl': f'https://cdn.example/{art}/manifest?signature=1'}]}]}

    def get(url):
        if url in pages:  # a listing's public page, or a picture of it
            return types.SimpleNamespace(ok=True, content=pages[url])
        art, name = url.split('?')[0].split('/')[-2:]
        if name == 'manifest':
            return types.SimpleNamespace(ok=True, content=b'M' + art.encode())
        fetched.append(url)
        data = list(fab[art][1].values())[int(name.split('.')[0]) - 1]
        return types.SimpleNamespace(ok=True, content=broken[art] if art in broken else data)

    def read_chunk(b):
        if b == b'unreadable':
            raise ValueError('not a chunk')
        return types.SimpleNamespace(data=b)

    readers = {'legendary.models.manifest': {'Manifest': types.SimpleNamespace(read_all=manifest_of)},
               'legendary.models.chunk': {'Chunk': types.SimpleNamespace(read_buffer=read_chunk)}}
    real = {name: sys.modules.get(name) for name in readers}
    for name, what in readers.items():
        sys.modules[name] = types.ModuleType(name)
        vars(sys.modules[name]).update(what)
    try:
        with scratch('fab-sync-check') as d:
            packs, index, stage = (os.path.join(d, n) for n in ('packs', 'index', 'staging'))
            os.makedirs(packs)
            report, changed_to, plan_to = (os.path.join(d, n) for n in ('failed.json', 'changed.txt', 'plan.json'))
            entries = [entry('Alpha', '1', [('r54', ['UE_5.4', 'UE_5.5'], 'b1'), ('r510', ['UE_5.10'], 'b1')]), entry('Beta', '2', [('t1', ['UE_5.4'], 'b1')])]

            def run(*more):
                """sync --download on the made-up library -> (the failure report, the changed folders)"""
                del fetched[:], said[:]
                sync(['--packs', packs, '--index', index, '--download', '--failed', report, '--changed', changed_to, *more])
                return json.load(open(report)), open(changed_to).read().split()

            def no_page(item, index_root):
                raise RuntimeError('the store did not answer')
            real_page, real_session = store_page, session

            with patched(me, session=lambda: ('token', 'account', 'someone'), library=lambda token, account: entries, fab_post=post, http_get=get,
                         STAGE=stage, log=lambda *a: said.append(' '.join(map(str, a))), store_page=no_page):
                # the plan says which Unreal versions a new pack's build covers; without --engine it is the newest build
                sync(['--packs', packs, '--plan', plan_to])
                rows = json.load(open(plan_to))['new']
                assert [(r['artifact'], r['engines']) for r in rows] == [('r510', ['UE_5.10']), ('t1', ['UE_5.4'])], rows
                sync(['--packs', packs, '--plan', plan_to, '--engine', '5.4'])
                rows = json.load(open(plan_to))['new']
                assert [(r['artifact'], r['engines']) for r in rows] == [('r54', ['UE_5.4', 'UE_5.5']), ('t1', ['UE_5.4'])], rows
                assert any('new: Alpha (UE_5.4, UE_5.5)' in l for l in said), said
                assert not os.path.exists(os.path.join(packs, '.shelf-lock')) and os.listdir(packs) == []  # a plan writes nothing
                alpha, beta = (os.path.join(packs, r['slug']) for r in rows)

                # the store page in the index is written whole: when that fails, the one from before is still there
                listed, page = 'https://www.fab.com/i/listings/made-up', os.path.join(index, 'a_page')

                def lists(text):
                    pages[listed] = json.dumps({'description': f'<p>{text}</p>', 'user': {'sellerName': 'A seller'},
                                                'thumbnails': [{'images': [{'url': 'https://media.example/c.jpg', 'width': 640}]}]}).encode()
                pages['https://media.example/c.jpg'] = b'a picture'
                lists('first')
                real_page({'title': 'A page', 'slug': 'a_page', 'listing': 'made-up'}, index)
                with failing_write('pack.json'):
                    lists('second')
                    try:
                        real_page({'title': 'A page', 'slug': 'a_page', 'listing': 'made-up'}, index)
                        raise AssertionError('must fail')
                    except OSError:
                        pass
                was = json.load(open(os.path.join(page, 'pack.json')))
                assert (was['description'], was['seller'], was['cover']) == ('first', 'A seller', 'cover.jpg'), was
                assert sorted(os.listdir(page)) == ['cover.jpg', 'gallery', 'pack.json']

                def state(pack=alpha):
                    """What the pack is now: its build, its file, and what else lies in its folder."""
                    f = glob_one(os.path.join(pack, 'unreal'))
                    return json.load(open(os.path.join(pack, 'pack.json')))['build'], open(f, 'rb').read() if f else None, sorted(os.listdir(pack))
                whole = ['pack.json', 'unreal', 'unreal.manifest']

                # two new packs, one of them damaged on the way: it fails alone, is reported, and leaves nothing behind
                broken['t1'] = b'damaged'
                failed, changed = run('--engine', '5.4')
                assert failed == [{'title': 'Beta', 'slug': os.path.basename(beta), 'error': 'Content/Beta/t.uasset failed its SHA1 check'}], failed
                assert changed == [os.path.basename(alpha)] and os.listdir(packs) == [os.path.basename(alpha)]
                assert state() == ('b1', b'alpha one', whole) and open(os.path.join(alpha, 'unreal.manifest'), 'rb').read() == b'Mr54'
                assert json.load(open(os.path.join(alpha, 'pack.json')))['app'] == 'r54'
                assert any('no store page for Alpha' in l for l in said)  # the pack is in all the same
                broken.clear()
                # the pack was scanned since. Its verdict stands for as long as it holds the files that were scanned,
                # whatever fails on the way to an update, and goes the moment the new files are in
                verdict = os.path.join(index, os.path.basename(alpha), 'safety.json')

                def scanned():
                    os.makedirs(os.path.dirname(verdict), exist_ok=True)
                    open(verdict, 'w').write('{"level": "ok", "complete": true, "findings": []}')
                scanned()
                entries.pop()  # Beta is not in the library any more

                # the seller ships a new build of Alpha. It does not fit: refused before a single chunk is fetched
                fab['r54'] = ('b2', {'Content/Alpha/a.uasset': b'alpha two, longer'})
                entries[0]['projectVersions'][0]['buildVersions'][0]['buildVersion'] = 'b2'
                with patched(sync_safe, free=lambda folder: SPACE_MARGIN + 10):
                    failed, changed = run()
                assert len(failed) == 1 and failed[0]['error'].startswith('not enough space for Alpha'), failed
                assert changed == [] and fetched == [] and state() == ('b1', b'alpha one', whole)
                # damaged on the way, in two manners; the damaged chunk is not kept for the next try
                for damage, word in ((b'damaged', 'failed its SHA1 check'), (b'unreadable', 'not a chunk')):
                    broken['r54'] = damage
                    failed, changed = run()
                    assert word in failed[0]['error'] and changed == [] and state() == ('b1', b'alpha one', whole), failed
                    assert len(fetched) == 1 and os.listdir(os.path.join(stage, os.path.basename(alpha))) == []
                broken.clear()
                # the staging folder and the library on two disks: each is asked for what is about to be written to it
                with patched(sync_safe, device=lambda folder: folder):
                    for full in (stage, packs):
                        with patched(sync_safe, free=lambda folder, full=full: 0 if folder == full else 10 ** 12):
                            failed, changed = run()
                        assert failed[0]['error'].startswith('not enough space for Alpha') and f'{full} has' in failed[0]['error'], (full, failed)
                        assert changed == [] and fetched == [] and state() == ('b1', b'alpha one', whole)
                # the swap fails: moving the old copy aside, then moving the new one in
                for step in ('aside', 'in'):
                    with failing(step):
                        failed, changed = run()
                    assert step in failed[0]['error'] and changed == [] and state() == ('b1', b'alpha one', whole), (step, failed, state())
                # the pack's chunks have been in the staging folder since then. A disk they have filled does not
                # refuse the pack at the next run: only the chunks still to come are asked for (here none)
                assert len(os.listdir(os.path.join(stage, os.path.basename(alpha)))) == 1
                with patched(sync_safe, device=lambda folder: folder, free=lambda folder: 0 if folder == stage else 10 ** 12), failing('in'):
                    failed, changed = run()
                assert failed[0]['error'] == 'made-up failure: in' and fetched == [] and state() == ('b1', b'alpha one', whole), failed
                # the old copy could not even be put back (or the run was killed there): the next run does that first,
                # also when its own download then comes to nothing
                with failing('back'):
                    failed, changed = run()
                assert len(failed) == 1 and state() == ('b1', None, ['pack.json', 'unreal.manifest', 'unreal.swap-old'])
                with patched(sync_safe, free=lambda folder: 0):
                    failed, changed = run()
                assert len(failed) == 1 and state() == ('b1', b'alpha one', whole)
                assert os.path.exists(verdict)  # the old files, through every failure so far: their verdict still holds
                # pack.json and the manifest beside it are written whole: when the last step of that fails, the file
                # from before is still there and no half one beside it. The new files are in by then and pack.json
                # still names the old build, so the next run takes the update again. The verdict of the old files is
                # gone although the download counts as failed
                for name in ('unreal.manifest', 'pack.json'):
                    with failing_write(name):
                        failed, changed = run()
                    assert failed[0]['error'] == f'made-up failure: writing {name}' and changed == [], (name, failed)
                    assert state() == ('b1', b'alpha two, longer', whole) and open(os.path.join(alpha, 'unreal.manifest'), 'rb').read() == b'Mr54'
                    assert not os.path.exists(verdict), name
                    scanned()
                # the old copy cannot be deleted: the new one is in, which is not a failure; the next run deletes it
                with failing('delete'):
                    failed, changed = run()
                assert failed == [] and changed == [os.path.basename(alpha)] and not os.path.exists(verdict)
                assert state() == ('b2', b'alpha two, longer', ['pack.json', 'unreal', 'unreal.manifest', 'unreal.swap-old'])
                scanned()  # ... and a run that brings nothing leaves a verdict alone
                failed, changed = run()
                assert failed == [] and changed == [] and state() == ('b2', b'alpha two, longer', whole) and os.path.exists(verdict)
                assert open(os.path.join(alpha, 'unreal.manifest'), 'rb').read() == b'Mr54'
                assert not os.path.exists(os.path.join(stage, os.path.basename(alpha)))  # its chunks are gone once it is in

                # Epic refuses the sign-in in the middle of a run (the real session and token call, on a token that
                # has run out): the pack that arrived before is whole and in --changed, so that it gets indexed, the
                # other two are in the report, and the tool still exits with Epic's refusal
                entries += [entry(t, n, [(a, ['UE_5.4'], 'b1')]) for t, n, a in (('Gamma', '3', 'g1'), ('Delta', '4', 'd1'), ('Epsilon', '5', 'e1'))]
                fab.update({a: ('b1', {f'Content/{a}/a.uasset': a.encode()}) for a in ('g1', 'd1', 'e1')})
                gamma, delta, epsilon = (slug_for(e, a) for e, a in zip(entries[1:], ('g1', 'd1', 'e1')))
                tokens = {'access_token': 'made-up', 'refresh_token': 'made-up', 'account_id': 'account', 'expires_at': '2020-01-01T00:00:00.000Z'}
                asked = []

                def epic(req, timeout=60):
                    asked.append(req)
                    if len(asked) == 3:  # the run's own sign-in, the first pack's, then this one
                        raise urllib.error.HTTPError(req.full_url, 503, 'Service Unavailable', {}, io.BytesIO(b'{"errorMessage": "made up"}'))
                    return io.BytesIO(json.dumps(tokens).encode())
                with patched(me, session=real_session, load=lambda: tokens, store=lambda t: None), patched(sync_safe, urlopen=epic):
                    try:
                        run()
                        raise AssertionError('must stop')
                    except SystemExit as stop:
                        assert stop.code == 'Epic refused the sign-in (503): made up', stop.code
                refusal = 'Epic refused the sign-in (503): made up'
                assert open(changed_to).read().split() == [gamma], open(changed_to).read()
                assert json.load(open(report)) == [{'title': 'Delta', 'slug': delta, 'error': refusal},
                                                   {'title': 'Epsilon', 'slug': epsilon, 'error': 'not tried: ' + refusal}], open(report).read()
                assert state(os.path.join(packs, gamma)) == ('b1', b'g1', whole) and sorted(os.listdir(packs)) == sorted([os.path.basename(alpha), gamma])
                assert any(l.startswith('SYNC STOPPED 1 downloaded, 2 not') for l in said), said
                failed, changed = run()  # signed in again: the two that were left
                assert failed == [] and changed == [delta, epsilon]

                # someone else is writing to the library: exit code 3, and no report that could be taken for this run's
                other_writer(packs)
                with contextlib.redirect_stdout(io.StringIO()) as out:
                    try:
                        run()
                        raise AssertionError('two writers')
                    except SystemExit as stop:
                        assert stop.code == 3 and 'the library is in use' in out.getvalue() and not os.path.exists(report)
    finally:
        for name, module in real.items():
            if module is None:
                del sys.modules[name]
            else:
                sys.modules[name] = module
    print('fab_sync.py: ok')


def glob_one(folder):
    """For the self-check: the one file under a folder, or None."""
    found = [os.path.join(r, f) for r, _, fs in os.walk(folder) for f in fs]
    return found[0] if len(found) == 1 else None


def main():
    cmd = sys.argv[1] if len(sys.argv) > 1 else ''
    if cmd == '--self-check':
        _check()
    elif cmd == 'login-url':
        print(LOGIN_URL)
    elif cmd == 'login' and len(sys.argv) > 2:
        code = (sys.stdin.read() if sys.argv[2] == '-' else sys.argv[2]).strip()
        if code.startswith('{'):  # the whole JSON page pasted: take its authorizationCode
            code = json.loads(code).get('authorizationCode') or ''
        t = token_call({'grant_type': 'authorization_code', 'code': code})
        store(t)
        print(f"signed in as {t.get('displayName', '?')}")
    elif cmd == 'whoami':
        _, account, name = session()
        print(f'{name} ({account})')
    elif cmd == 'library' and len(sys.argv) > 2:
        token, account, _ = session()
        items = library(token, account)
        json.dump(items, open(sys.argv[2], 'w'), indent=1)
        print(f'{len(items)} library entries -> {sys.argv[2]}')
    elif cmd == 'sync':
        sync(sys.argv[2:])
    elif cmd == 'logout':
        forget()
        print('signed out')
    else:
        sys.exit(__doc__)


if __name__ == '__main__':
    main()
