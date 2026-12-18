#!/usr/bin/env python3
"""Your itch.io library: what you own, compared with the packs on disk, and the new or changed files downloaded.

    itch_sync.py login -                  an itch.io API key (itch.io/user/settings/api-keys) read from stdin, kept in the
                                          system keyring (secret-tool service asset-shelf, account itch)
    itch_sync.py sync --packs <dir> --index <dir> [--plan <out.json>] [--download] [--changed <out.txt>]
                                          [--failed <out.json>: with --download, the packs that failed, as a list of
                                           {"title", "slug", "error"}; an empty list when none did]
                                          [--only <text in the pack's folder name, such as a creator>]
                                          [--skip <text in the pack's folder name>]... (any number: those packs are left alone)
                                          [--free <file of game page URLs>: free games you do not own, instead of your library]
    itch_sync.py --self-check             the tool's own check: no network, a made-up library

A run that went through ends with code 0, also when some packs failed (they are in --failed); another code means it
could not run at all: 3 when another job is changing the library (--download takes the library's lock, a plan does not).

Per game, one model format is kept (FBX, else Blend, glTF, OBJ, else a zip of unknown content; engine copies skipped),
in <packs>/itch_<creator>_<title>_<game id>/raw/<format>/; a game shipping only a .unitypackage gets its models and
textures pulled out into raw/unity. <pack>/itch.json records each kept file's upload id and MD5, so a later sync knows
what changed; files from before it existed are recognised by name and size. A file keeps its upload's name as far as
that is plain Latin letters, and always a stem and its ending; where that is not the name an earlier version gave it,
the game's record is believed only for the files that are on disk, the others are fetched again, and the file under
the earlier name goes. Every download is checked against the MD5 itch.io gives. The store page (cover, screenshots,
licence words) goes to <index>/<pack>/pack.json. A game is known by the id in its itch.json: when its creator renames
it, it stays in the folder it has. A --free game is picked by hand: when it is on disk whole it comes off the
library's removed list, if it was on it, also when its files were there already (left by a removal, or by a run that
was stopped before its end), and is named in --changed.
"""
import contextlib, gzip, html, json, os, re, shutil, subprocess, sys, tarfile, time, urllib.error, urllib.parse, urllib.request, zlib

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # run with -I: the tools' own folder is not on the path
from library_lock import Busy, held
from removed import allow, listed, removed, without_removed
from sync_safe import unchecked

UA = {'User-Agent': 'Mozilla/5.0 (X11; Linux x86_64) Gecko/20100101 Firefox/140.0'}
RANK = ['fbx', 'blender', 'gltf', 'obj', 'other']
MODEL_EXT = ('.fbx', '.obj', '.blend', '.glb', '.gltf', '.png', '.jpg', '.jpeg', '.tga', '.tif', '.tiff')
API = 'https://api.itch.io'
STAGE = os.path.expanduser('~/.cache/asset-shelf/staging/itch')
# Downloads are a stranger's files: each has a ceiling, and so has what a .unitypackage may unpack to.
MAX_DOWNLOAD = 64 << 30  # one upload, when itch.io gives no size for it (it gives one for the files it hosts itself)
UNPACK_TOTAL = 64 << 30  # everything inside one .unitypackage, unpacked
UNPACK_ENTRY = 8 << 30   # one entry of it
UNPACK_COUNT = 400000    # its entries (four to an asset)
UNPACK_HEADER = 1 << 20  # one extended header in it (a long name, pax records): the tar reader holds those in memory
UNPACK_HEADERS = 8       # extended headers in a row before one entry (a real one has two or three): held together
PATHNAME_MAX = 4096      # an asset's path inside it: a path is short
FREE_MARGIN = 1 << 30    # left free on a disk after a download


def log(*a):
    """One line of progress. The app reads the lines by how they start (DOWNLOAD, FAIL, SYNC DONE), and a line can
    hold an upload's name, which is its creator's text: a line break in it does not start a new line."""
    print(time.strftime('%H:%M:%S'), ' '.join(' '.join(map(str, a)).splitlines()), flush=True)


KEY_FILE = os.path.expanduser('~/.config/asset-shelf/itch.key')


def key():
    if shutil.which('secret-tool'):
        for args in (['service', 'asset-shelf', 'account', 'itch'], ['service', 'itch']):  # the second: an older setup
            r = subprocess.run(['secret-tool', 'lookup', *args], capture_output=True, text=True)
            if r.stdout.strip():
                return r.stdout.strip()
    if os.path.exists(KEY_FILE):
        return open(KEY_FILE).read().strip()
    sys.exit('no itch.io API key: run "itch_sync.py login -" with the key on stdin')


def store_key(k):
    """The system keyring where there is one (secret-tool); otherwise a file only the user can read."""
    if shutil.which('secret-tool'):
        subprocess.run(['secret-tool', 'store', '--label', 'Asset Shelf: itch.io', 'service', 'asset-shelf', 'account', 'itch'], input=k, text=True, check=True)
        return
    os.makedirs(os.path.dirname(KEY_FILE), exist_ok=True)
    fd = os.open(KEY_FILE, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, 'w') as f:
        f.write(k)


class SameHost(urllib.request.HTTPRedirectHandler):
    """The API key goes to api.itch.io and nowhere else: urllib would send the Authorization header along to
    wherever a redirect points, so a redirect off the API (another host, or not https) is refused."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        u, a = urllib.parse.urlparse(newurl), urllib.parse.urlparse(API)
        if (u.scheme, u.netloc.lower()) != (a.scheme, a.netloc):
            raise urllib.error.HTTPError(req.full_url, code, 'itch.io sent the API call on to another address: not followed, the key stays with itch.io', headers, fp)
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def api_open(req, *handlers):
    return urllib.request.build_opener(SameHost, *handlers).open(req, timeout=60)


def api(path, k=None):
    return json.load(api_open(urllib.request.Request(API + path, headers={'Authorization': 'Bearer ' + (k or key())})))


def write_whole(path, text):
    """A file that is there whole or not at all: written beside itself as .part, then renamed into place."""
    part = path + '.part'
    try:
        with open(part, 'w', encoding='utf-8') as f:
            f.write(text)
            f.flush()
            with contextlib.suppress(OSError):  # not every network share can
                os.fsync(f.fileno())
        os.replace(part, path)
    except BaseException:
        with contextlib.suppress(OSError):
            os.remove(part)
        raise


def write_json(path, value):
    write_whole(path, json.dumps(value, indent=1))


def slug(s):
    return re.sub(r'[^A-Za-z0-9._ -]+', '', s).strip().replace(' ', '_')[:90] or 'x'


def short(s):
    return re.sub(r'[^A-Za-z0-9]+', '_', re.sub(r'[\(\[].*?[\)\]]', '', s)).strip('_')[:50]


def leaf(name, mark=''):
    """The file name an upload is kept under in raw/<format>/: its own as slug() leaves it, while that still has a
    stem and its ending. A name that loses one of them (no Latin letter before the ending, or too long to keep
    whole) gets "x" for the stem and keeps the ending: the indexer and the safety scan know an archive by it, and a
    file named just ".zip" once made download() take the whole format folder for its old unpacked copy.
    The ending is read from the name as it goes to disk, not as itch.io gives it: behind a line break, or anything
    else that is dropped, a ".zip" was not seen, and "..zip" and "...zip" came through as names.
    mark goes between the stem and the ending."""
    plain = re.sub(r'[^A-Za-z0-9._ -]+', '', name).strip().replace(' ', '_')  # what slug() makes of it, not yet cut
    ext = re.search(r'(\.[A-Za-z0-9]{1,12})?\Z', plain).group()
    stem = plain[:len(plain) - len(ext)]
    if not mark and len(plain) <= 90 and stem.strip('.'):
        return plain
    return (stem[:90 - len(ext) - len(mark)].strip('.') or 'x') + mark + ext


def names(keep):
    """{upload id: file name} for the uploads kept of one game. Two that come out as one name (also when only the
    case differs: not every disk tells) get their upload id into it, so the second is not written over the first."""
    plain = [leaf(u['filename']) for u, _ in keep]
    low = [n.lower() for n in plain]
    out = [n if low.count(n.lower()) == 1 else leaf(u['filename'], f"_{u['id']}") for (u, _), n in zip(keep, plain)]
    if len({n.lower() for n in out}) < len(out):  # an upload named like another one's name with its id: all get theirs
        out = [leaf(u['filename'], f"_{u['id']}") for u, _ in keep]
    return {u['id']: n for (u, _), n in zip(keep, out)}


def unpacked(archive):
    """The folder the indexer unpacks an archive into (index_raw.py: unpack): named like the archive, without its
    ending. None for a file the indexer does not unpack, which is also one with nothing but dots before the ending:
    ".zip" and "..zip" would name the folder the file is in, "...zip" the one above."""
    folder, ext = os.path.splitext(archive)  # dots a name starts with are no ending to splitext
    return folder if ext.lower() in ('.zip', '.7z', '.rar') else None


def fmt(name):
    """The model format an upload holds, judged by its file name; None for engine copies and non-model files. Whether
    it is an archive is judged by the name it gets on disk (leaf), as the indexer and download() will see it."""
    n = name.lower()
    if n.endswith('.unitypackage') or re.search(r'godot|unity|unreal|urp|hdrp|\.pck|\.exe|\.apk', n):
        return None
    for k, f in (('fbx', 'fbx'), ('blend', 'blender'), ('gltf', 'gltf'), ('glb', 'gltf'), ('obj', 'obj')):
        if k in n:
            return f
    return 'other' if re.search(r'\.(zip|7z|rar|z\d\d)\Z', leaf(name).lower()) else None  # .z01, .z02…: the other parts of a split zip


def wanted(uploads):
    """The uploads to keep: those of the best model format, else the largest .unitypackage (as 'unity')."""
    have = [(u, fmt(u.get('filename') or '')) for u in uploads if u.get('filename')]
    have = [(u, f) for u, f in have if f]
    if have:
        best = min(RANK.index(f) for _, f in have)
        return [(u, f) for u, f in have if RANK.index(f) == best]
    unity = [u for u in uploads if (u.get('filename') or '').lower().endswith('.unitypackage')]
    return [(max(unity, key=lambda u: u.get('size') or 0), 'unity')] if unity else []


def library():
    keys, page = [], 1
    while True:
        d = api(f'/profile/owned-keys?page={page}')
        keys += d['owned_keys']
        log(f'library: {len(keys)} keys')
        if len(d['owned_keys']) < d['per_page']:
            break
        page += 1
    games, seen = [], set()
    for k in keys:
        g = k['game']
        if g['id'] in seen:
            continue  # a game bought twice (bundles) is one pack
        if g.get('classification') == 'tool':
            continue  # a program (an editor, a generator) is not a pack of assets
        seen.add(g['id'])
        uploads = api(f"/games/{g['id']}/uploads?download_key_id={k['id']}").get('uploads', [])
        creator = g['user'].get('display_name') or g['user']['username']
        games.append({'game': g, 'key': k['id'], 'acquired': k.get('created_at', ''), 'creator': creator, 'uploads': uploads,
                      'slug': f"itch_{short(creator)}_{short(g['title'])}_{g['id']}"})
    return games


def free(listing):
    """Free games you do not own, from a text file of their page URLs (one a line): itch.io's API lists and serves a
    free game's files to any signed-in account. One page request per game, paced."""
    games = []
    for url in [l.strip().rstrip('/') for l in open(listing) if l.strip() and not l.startswith('#')]:
        time.sleep(10)
        try:
            gid = json.loads(get(url + '/data.json') or b'{}').get('id')
            g = api(f'/games/{gid}')['game']
            uploads = api(f'/games/{gid}/uploads').get('uploads', [])
        except Exception as e:
            log(f'  not found or not free: {url} ({type(e).__name__})')
            continue
        creator = g['user'].get('display_name') or g['user']['username']
        games.append({'game': g, 'key': None, 'acquired': '', 'creator': creator, 'uploads': uploads,
                      'slug': f"itch_{short(creator)}_{short(g['title'])}_{g['id']}"})
        log(f"free: {g['title']} ({len(uploads)} files)")
    return games


def record_path(packs, s):
    return os.path.join(packs, s, 'itch.json')


def game_id(rec):
    """The game an itch.json is for (the id itself, or a whole game object in records other tools wrote), as text."""
    game = rec.get('game') if isinstance(rec, dict) else None
    game = game.get('id') if isinstance(game, dict) else game
    return '' if game is None else str(game)


def on_disk(packs):
    """{game id: [pack folders]} from the itch.json of every itch_* folder. The folder name comes from the creator's
    and the game's names, which they can change; the id stays."""
    out = {}
    try:
        names = sorted(e.name for e in os.scandir(packs) if e.name.startswith('itch_') and e.is_dir())
    except OSError:
        return out
    for n in names:
        try:
            with open(record_path(packs, n), encoding='utf-8') as f:
                gid = game_id(json.load(f))
        except (OSError, ValueError):
            continue
        if gid:
            out.setdefault(gid, []).append(n)
    return out


def settle(games, packs):
    """A game that is on disk keeps the folder it has: after a rename on itch.io its new name would make a second
    folder, download it all again, and slip past the removed list."""
    have = on_disk(packs)
    for g in games:
        at = have.get(str(g['game']['id']), [])
        if at and g['slug'] not in at:
            log(f"  {g['game']['title']}: renamed on itch.io, stays in {at[0]}")
            g['slug'] = at[0]
        if len(at) > 1:
            log(f"  {g['game']['title']}: on disk more than once ({', '.join(at)}), using {g['slug']}")
    return games


def known(packs, g, keep):
    """The pack's record of its files; built from the files on disk the first time (name and size)."""
    rp = record_path(packs, g['slug'])
    try:
        with open(rp, encoding='utf-8') as f:
            rec = json.load(f)
        if isinstance(rec, dict) and isinstance(rec.get('files'), dict) and all(isinstance(v, dict) for v in rec['files'].values()):
            return present(packs, g, keep, rec)
        why = 'not a record of files'
    except FileNotFoundError:
        why = None  # none yet: built from the files below
    except (OSError, ValueError) as e:
        why = type(e).__name__
    if why:
        # A record that is there but cannot be read (cut short, a passing error of the network share) is not rebuilt
        # from the files: that would stamp them with the MD5 itch.io gives today and hide an update for good. With
        # nothing known, the pack counts as updated and its files are fetched and checked again.
        log(f"  {g['game']['title']}: its itch.json cannot be read ({why}), its files will be fetched again")
        return {'game': g['game']['id'], 'files': {}}
    raw = os.path.join(packs, g['slug'], 'raw')
    if not os.path.isdir(raw):
        return None
    files, name = {}, names(keep)
    for u, f in keep:
        p = os.path.join(raw, f, name[u['id']])
        # itch.io gives no size for some uploads (externally stored ones): then the file being there is enough
        same_size = os.path.exists(p) and (not u.get('size') or os.path.getsize(p) == u.get('size'))
        if f == 'unity' and os.path.isdir(os.path.join(raw, 'unity')) or same_size:
            files[str(u['id'])] = {'md5': u.get('md5_hash'), 'filename': u['filename'], 'format': f}
    if not files:
        return None
    rec = {'game': g['game']['id'], 'files': files}
    with contextlib.suppress(OSError):  # a plan also runs on a library it may only read: then it is built again next time
        write_json(rp, rec)
    return rec


def present(packs, g, keep, rec):
    """The record, for two kinds of game without the files that are not on disk, which then count as changed and are
    fetched again. One: a game with an upload whose file name is not the one earlier versions gave it (slug() of the
    upload's name; leaf() or names() made another). Those versions lost such a game's files and still recorded them:
    two uploads of one name were one file, and after a name without a Latin letter the whole format folder was
    deleted. Two: a game from the removed list that was picked again (g['removed']): what a removal that did not get
    to its end left can be the record without the files. Any other record is taken as it is, so a pack that was
    emptied on purpose stays empty."""
    name = names(keep)
    if not g.get('removed') and all(f == 'unity' or name[u['id']] == slug(u['filename']) for u, f in keep):
        return rec
    raw = os.path.join(packs, g['slug'], 'raw')
    lost = {str(u['id']) for u, f in keep
            if not (has_files(os.path.join(raw, 'unity')) if f == 'unity' else os.path.isfile(os.path.join(raw, f, name[u['id']])))} & set(rec['files'])
    if not lost:
        return rec
    log(f"  {g['game']['title']}: {len(lost)} of its files are in its record but not on disk under the name they have now, to be fetched again")
    return dict(rec, files={i: v for i, v in rec['files'].items() if i not in lost})


def plan(games, packs):
    out = {'new': [], 'updated': [], 'same': [], 'newer_engine': []}
    for g in games:
        keep = wanted(g['uploads'])
        if not keep:
            continue
        row = {'title': g['game']['title'], 'slug': g['slug'], 'game': g['game']['id']}
        rec = known(packs, g, keep)
        if rec is None:
            out['new'].append(row)
            continue
        now = {str(u['id']): u.get('md5_hash') for u, _ in keep}
        had = {i: f.get('md5') for i, f in rec['files'].items()}
        if now == had:
            out['same'].append(row)
        else:
            changed = sorted(u['filename'] for u, _ in keep if had.get(str(u['id'])) != u.get('md5_hash'))
            out['updated'].append(dict(row, had=f"{len(had)} files", build=', '.join(changed)[:200]))
    return out


def download_url(g, u):
    req = urllib.request.Request(f"https://api.itch.io/uploads/{u['id']}/download" + (f"?download_key_id={g['key']}" if g['key'] else ''),
                                 headers={'Authorization': 'Bearer ' + key()})

    class NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, *a, **k):
            return None
    try:
        urllib.request.build_opener(NoRedirect).open(req, timeout=60)
    except urllib.error.HTTPError as e:
        loc = e.headers.get('Location')
        if loc and 'dropbox.com' in loc:
            loc = loc.replace('dl=0', 'dl=1')
        return loc
    return None


def curl(url, out, cap, run=subprocess.run):
    """Downloads url to out, https only, at most cap bytes: curl refuses a larger file up front when the server says
    its size, and stops at cap when it does not. (exit code, what curl said)."""
    r = run(['curl', '-sSL', '--fail', '--retry', '3', '--proto', '=https', '--proto-redir', '=https', '--max-filesize', str(cap),
             '-o', out, '--', url], capture_output=True, text=True)
    return r.returncode, r.stderr.strip()


def fetch(g, u, dest):
    """One upload to dest: to dest.part first, moved into place only when its size and MD5 are what itch.io gives."""
    import hashlib
    name, size = u['filename'], u.get('size') or 0
    if size > MAX_DOWNLOAD:
        raise RuntimeError(f"{name}: {size / 1e9:.0f} GB, over the {MAX_DOWNLOAD >> 30} GB one file may be")
    url = download_url(g, u)
    if not url or urllib.parse.urlparse(url).scheme != 'https' or not urllib.parse.urlparse(url).hostname:
        raise RuntimeError(f"no https download link for {name}")
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    part, cap = dest + '.part', size or MAX_DOWNLOAD
    try:
        code, said = curl(url, part, cap)
        if code == 63:  # curl: over --max-filesize
            raise RuntimeError(f"{name}: larger than " + (f"the {size} bytes itch.io gives for it" if size else f"the {MAX_DOWNLOAD >> 30} GB one file may be"))
        if code:
            raise RuntimeError(f"{name}: curl {code} {said[:120]}")
        got = os.path.getsize(part)
        if got > cap or size and not u.get('md5_hash') and got != size:  # an older curl does not stop at the ceiling itself
            raise RuntimeError(f"{name}: {got} bytes came, not the {size or cap} expected")
        h = hashlib.md5()
        with open(part, 'rb') as f:
            for b in iter(lambda: f.read(1 << 20), b''):
                h.update(b)
        if u.get('md5_hash') and h.hexdigest() != u['md5_hash']:
            raise RuntimeError(f"{name}: MD5 does not match what itch.io gives")
        os.replace(part, dest)
    except BaseException:
        with contextlib.suppress(OSError):  # no half file left in the library
            os.remove(part)
        raise


UNITY_ROLES = {'_BaseMap': 'base', '_MainTex': 'base', '_BaseColorMap': 'base', '_BumpMap': 'normal', '_NormalMap': 'normal',
               '_EmissionMap': 'emit'}


def unity_materials(paths, mats, metas, prefabs=None):
    """Which texture each model's materials use, from Unity's own files: a model's .meta maps its material names to
    Unity materials (externalObjects), a .mat names its textures by guid. {model path: {material: {role: texture path,
    "color": [r, g, b, a]}}}, paths as inside the package. Models without such a map are matched by material name."""
    by_guid = {}
    for guid, text in mats.items():
        roles = {}
        for prop, tex in re.findall(r'- (_\w+):[ \t]*\r?\n[ \t]*m_Texture: \{fileID: -?\d+, guid: ([0-9a-f]{32})', text):
            if UNITY_ROLES.get(prop) and tex in paths and UNITY_ROLES[prop] not in roles:
                roles[UNITY_ROLES[prop]] = paths[tex]
        c = re.search(r'- _BaseColor: \{r: ([\d.e-]+), g: ([\d.e-]+), b: ([\d.e-]+), a: ([\d.e-]+)\}', text) or \
            re.search(r'- _Color: \{r: ([\d.e-]+), g: ([\d.e-]+), b: ([\d.e-]+), a: ([\d.e-]+)\}', text)
        if c:
            roles['color'] = [round(float(x), 4) for x in c.groups()]
        by_guid[guid] = roles
    by_name = {os.path.splitext(os.path.basename(paths[g]))[0]: r for g, r in by_guid.items() if g in paths}
    out = {}
    for guid, meta in metas.items():
        path = paths.get(guid, '')
        if not path.lower().endswith(('.fbx', '.obj', '.blend')):
            continue
        links = re.findall(r'type: UnityEngine:Material[ \t]*\r?\n[ \t]*assembly: [^\n]*\n[ \t]*name: ([^\n]+)\n[ \t]*second: \{fileID: -?\d+, guid: ([0-9a-f]{32})', meta)
        out[path] = {name.strip(): by_guid[g] for name, g in links if g in by_guid}
    # a prefab variant of a model can swap its materials slot by slot (m_Materials.Array.data[i]): what Unity shows.
    # ponytail: only variants overriding one renderer (the model's single mesh); a plain prefab's own MeshRenderer is skipped
    for pg in sorted(prefabs or {}, key=lambda g: paths.get(g, '')):
        hits = re.findall(r'- target: \{fileID: (-?\d+), guid: ([0-9a-f]{32}),?[ \t]*(?:\r?\n[ \t]*)?(?:type: \d+\}[ \t]*\r?\n[ \t]*)?'
                          r'propertyPath: m_Materials\.Array\.data\[(\d{1,3})\][ \t]*\r?\n[ \t]*value:[^\n]*\n[ \t]*'
                          r'objectReference: \{fileID: -?\d+, guid: ([0-9a-f]{32})', prefabs[pg])
        if not hits or max(int(i) for _, _, i, _ in hits) > 64 or len({(f, m) for f, m, _, _ in hits}) != 1 or paths.get(hits[0][1], '') not in out:
            continue
        model = out[paths[hits[0][1]]]
        if '@slots' in model:
            continue  # the first variant (by path) wins
        slots = [None] * (max(int(i) for _, _, i, _ in hits) + 1)
        for _, _, i, mg in hits:
            if mg in paths and mg in by_guid:
                slots[int(i)] = os.path.splitext(os.path.basename(paths[mg]))[0]
        if any(slots):
            model['@slots'] = slots
    out['*'] = by_name  # Unity's "search by name": a model material named like a .mat
    return out


class Entry(tarfile.TarInfo):
    """The limits tarfile needs before from_unitypackage's loop sees an entry: it reads an extended header (pax
    records, a GNU long name) and a sparse file's map whole into memory, whatever size the package claims for them.
    Headers are capped, one by one and as a run before one entry; sparse files, which no Unity package holds, are
    refused."""

    def _proc_member(self, t):
        if self.type == tarfile.GNUTYPE_SPARSE:
            self._proc_gnusparse_10(t)  # refused like its pax form below
        if self.type in (tarfile.XHDTYPE, tarfile.XGLTYPE, tarfile.SOLARIS_XHDTYPE, tarfile.GNUTYPE_LONGNAME, tarfile.GNUTYPE_LONGLINK):
            size = self.size
            if self.type == tarfile.XGLTYPE:  # a global header stays for the rest of the archive: they share one allowance
                size = t.global_headers = getattr(t, 'global_headers', 0) + self.size
            # tarfile reads what follows such a header from inside the call that still holds it, so a run of them
            # before one entry is in memory all at once, and a long run ends in the reader's stack running out: a
            # run shares the allowance of one header and has an end
            t.run, t.run_size = getattr(t, 'run', 0) + 1, getattr(t, 'run_size', 0) + self.size
            if max(size, t.run_size) > UNPACK_HEADER or t.run > UNPACK_HEADERS:
                raise RuntimeError(f'{os.path.basename(t.name)}: past the unpacking limit ({UNPACK_HEADER >> 10} KB for the extended headers '
                                   f'before one entry, {UNPACK_HEADERS} of them)')
        else:
            t.run = t.run_size = 0  # an entry itself: the next one starts a new run
        return super()._proc_member(t)

    def _proc_gnusparse_10(self, *a):  # the map of a sparse file in pax form: read from the archive without end
        raise RuntimeError(f'{os.path.basename(a[-1].name)}: a sparse file inside, which a Unity package does not have')


def from_unitypackage(pkg, dest):
    """Models and textures out of a .unitypackage (a tar.gz of <guid>/asset + <guid>/pathname), streamed; each asset
    parked under its guid until its path is known. Paths outside dest are refused. Unity's material links (which
    texture each model uses) go to <dest>/materials.unity.json. Returns how many files it put in place; a package
    past the unpacking limits (UNPACK_*), cut short or damaged stops with an error."""
    try:
        return unpack(pkg, dest)
    except (EOFError, gzip.BadGzipFile, zlib.error, tarfile.TarError) as e:
        raise RuntimeError(f'{os.path.basename(pkg)}: not a whole Unity package, cut short or damaged ({e})') from e


def unpack(pkg, dest):
    park, paths, mats, metas, prefabs = os.path.join(dest, '.guid'), {}, {}, {}, {}
    kept, KEEP, MAXN = 0, 64 << 20, 50000  # a package is a stranger's file: what is held in memory has a total cap
    seen = total = 0
    os.makedirs(park, exist_ok=True)
    past = RuntimeError(f'{os.path.basename(pkg)}: past the unpacking limit ({UNPACK_COUNT} entries, '
                        f'{UNPACK_ENTRY / 2 ** 30:g} GB for one, {UNPACK_TOTAL / 2 ** 30:g} GB in all)')
    with gzip.open(pkg) as z, tarfile.open(pkg, 'r|', z, tarinfo=Entry) as t:
        for m in t:
            t.members.clear()  # tarfile keeps every entry it has read: over a large package that is memory for nothing
            seen, total = seen + 1, total + m.size
            if seen > UNPACK_COUNT or m.size > UNPACK_ENTRY or total > UNPACK_TOTAL:
                raise past
            parts = m.name.strip('./').split('/')
            if len(parts) != 2 or not m.isfile():
                continue
            guid, kind = parts
            if not re.fullmatch(r'[0-9a-fA-F]{32}', guid):
                continue
            if kind == 'pathname':
                # only the start is read, and the paths count towards what is held in memory like the rest
                path = (t.extractfile(m).read(PATHNAME_MAX).decode('utf-8', 'replace').splitlines() or [''])[0]
                kept += len(path)
                if kept > KEEP:
                    raise RuntimeError(f'{os.path.basename(pkg)}: its file paths alone are past what is held in memory')
                paths[guid] = path
            elif kind == 'asset.meta' and m.size < (1 << 20) and kept + m.size <= KEEP and len(metas) < MAXN:
                metas[guid] = t.extractfile(m).read().decode('utf-8', 'replace')
                kept += m.size
            elif kind == 'asset':
                src = t.extractfile(m)
                with open(os.path.join(park, guid), 'wb') as f:
                    if m.size < (1 << 20):  # small: kept in memory too, in case it is a .mat (YAML; its path comes later)
                        data = src.read()
                        f.write(data)
                        if b'm_TexEnvs' in data and kept + len(data) <= KEEP and len(mats) < MAXN:
                            mats[guid] = data.decode('utf-8', 'replace')
                            kept += len(data)
                        elif b'm_Materials.Array.data' in data and kept + len(data) <= KEEP and len(prefabs) < MAXN:
                            prefabs[guid] = data.decode('utf-8', 'replace')
                            kept += len(data)
                    else:
                        shutil.copyfileobj(src, f)
        # tarfile ends without a word where a package cut short stops in a header, so a download nobody could check
        # (no MD5, no size) would pass with files missing. The gzip stream is read to its end: a short one raises.
        while (b := z.read(1 << 20)):
            total += len(b)
            if total > UNPACK_TOTAL:
                raise past
    root, placed = os.path.realpath(dest), 0
    for guid, path in paths.items():
        if '\0' in path:
            continue
        src = os.path.join(park, guid)
        to = os.path.realpath(os.path.join(dest, path.lstrip('/')))
        if not os.path.exists(src) or not to.startswith(root + os.sep) or not to.lower().endswith(MODEL_EXT):
            continue
        os.makedirs(os.path.dirname(to), exist_ok=True)
        os.replace(src, to)
        placed += 1
    shutil.rmtree(park)
    with open(os.path.join(dest, 'materials.unity.json'), 'w') as f:
        json.dump(unity_materials(paths, {g: t for g, t in mats.items() if paths.get(g, '').endswith('.mat')}, metas,
                                   {g: t for g, t in prefabs.items() if paths.get(g, '').endswith('.prefab')}), f, indent=1)
    return placed


def itch_host(url):
    """Only https URLs on itch.io's own hosts (the pages and img.itch.zone) are fetched for store pages: links scraped
    from a page could otherwise point anywhere, file:// included."""
    u = urllib.parse.urlparse(url)
    host = (u.hostname or '').lower()
    return u.scheme == 'https' and (host == 'itch.io' or host.endswith('.itch.io') or host == 'itch.zone' or host.endswith('.itch.zone'))


def get(url):
    if not itch_host(url):
        log(f'  skipped a link that is not https on itch.io: {url[:80]}')
        return None
    for i in range(3):
        try:
            return urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=30).read()
        except Exception:
            time.sleep(2 * (i + 1))
    return None


def licence(creator, text):
    t = text.lower()
    if re.search(r'\bcc0\b|creative commons zero|public domain', t):
        return 'CC0: any use, no credit needed'
    if 'emaceart' in creator.lower():
        return 'EmaceArt Asset License: commercial use, no credit; no resale or redistribution'
    if re.search(r'cc[- ]by\b|creative commons attribution', t):
        return 'CC-BY: credit the author'
    return 'Unknown: read the game page'


def store_page(g, index):
    d = os.path.join(index, g['slug'])
    if os.path.exists(os.path.join(d, 'pack.json')):
        return
    os.makedirs(os.path.join(d, 'gallery'), exist_ok=True)
    game = g['game']
    time.sleep(10)  # itch.io answers 429 to a run of page requests: one game page every ten seconds at most
    page = (get(game['url']) or b'').decode('utf-8', 'replace')
    m = re.search(r'formatted_description.*?</div>\s*</div>', page, re.S)
    text = re.sub(r'\s+', ' ', re.sub(r'<[^>]+>', ' ', html.unescape(m.group(0) if m else ''))).strip()
    cover = None
    if game.get('cover_url') and (b := get(game['cover_url'])):
        open(os.path.join(d, 'cover.jpg'), 'wb').write(b)
        cover = 'cover.jpg'
    shots = re.findall(r'<a[^>]+data-image_lightbox[^>]+href="([^"]+)"', page)
    gallery = []
    for i, u in enumerate(shots[:12]):
        if (b := get(html.unescape(u))):
            p = f'gallery/{i + 1:02d}.jpg'
            open(os.path.join(d, p), 'wb').write(b)
            gallery.append(p)
    desc = ((game.get('short_text') or '') + '\n\n' + text[:900]).strip()
    write_json(os.path.join(d, 'pack.json'),
               {'title': game['title'], 'seller': g['creator'], 'category': 'itch.io', 'tags': ['itch.io'],
                'licence': licence(g['creator'], text), 'url': game['url'], 'acquired': g['acquired'], 'description': desc,
                'cover': cover, 'gallery': gallery, 'source': 'itch.io'})


def there(path):
    """The nearest folder that exists at or above path (a new pack's folder is not there yet)."""
    path = os.path.abspath(path)
    while not os.path.exists(path) and os.path.dirname(path) != path:
        path = os.path.dirname(path)
    return path


def free_bytes(path):
    """Free space on the disk path is on; None when the system cannot tell."""
    try:
        return shutil.disk_usage(there(path)).free
    except OSError:
        return None


def room(todo, packs, title):
    """Stops a pack that does not fit before any of it is downloaded, as far as itch.io gives the sizes: every file
    lands in the library (a .unitypackage unpacked, counted as its own size), a .unitypackage in the staging folder
    first."""
    lib = sum(u.get('size') or 0 for u, _ in todo)
    stage = sum(u.get('size') or 0 for u, f in todo if f == 'unity')
    try:
        one_disk = os.stat(there(packs)).st_dev == os.stat(there(STAGE)).st_dev
    except OSError:
        one_disk = False
    for need, where in ((lib + stage, packs),) if one_disk else ((lib, packs), (stage, STAGE)):
        free = free_bytes(where)
        if need and free is not None and need + FREE_MARGIN > free:
            raise RuntimeError(f"not enough disk space for {title}: it needs {need / 1e9:.1f} GB and {FREE_MARGIN / 1e9:.0f} GB to spare, "
                               f"{free / 1e9:.1f} GB are free in {where}")


def mend(live):
    """After a run that died in the middle of swap_in: the copy it had moved aside (<live>.old) goes back when the new
    one never arrived, and is cleared away when it did."""
    old = live + '.old'
    if os.path.lexists(old):
        if os.path.lexists(live):
            shutil.rmtree(old)
        else:
            os.rename(old, live)


def swap_in(new, live, move=os.rename, then=None):
    """The finished folder new takes live's place the way a careful installer does it: the copy in use is moved aside,
    the new one moved in, and only then the old one deleted; if the new one cannot be moved in, the old one goes back.
    then() runs as soon as the new copy is in, before the old one is deleted."""
    mend(live)
    old, had = live + '.old', os.path.lexists(live)
    if had:
        move(live, old)
    try:
        move(new, live)
    except BaseException:
        if had:
            os.rename(old, live)
        raise
    if then:
        then()
    if had:
        shutil.rmtree(old, ignore_errors=True)


def has_files(folder):
    return any(f != 'materials.unity.json' for _, _, files in os.walk(folder) for f in files)


def download(g, packs, index):
    """The game's uploads that are new or changed, each checked before it takes its place. With the first file that
    is replaced, the pack loses what the safety scan said of the files it held before (sync_safe.unchecked): a sync
    with no index run behind it would leave it "checked" on files it no longer holds."""
    keep = wanted(g['uploads'])
    raw = os.path.join(packs, g['slug'], 'raw')
    rec = known(packs, g, keep) or {'game': g['game']['id'], 'files': {}}
    todo = [(u, f) for u, f in keep if not (u.get('md5_hash') and rec['files'].get(str(u['id']), {}).get('md5') == u['md5_hash'])]
    name = names(keep)
    taken = {n.lower() for n in name.values()}
    room(todo, packs, g['game']['title'])
    for u, f in todo:
        log(f"  {u['filename']} ({(u.get('size') or 0) / 1e6:.0f} MB)")
        if f == 'unity':
            pkg, live, part = os.path.join(STAGE, slug(u['filename'])), os.path.join(raw, 'unity'), os.path.join(raw, 'unity.part')
            mend(live)
            try:
                fetch(g, u, pkg)
                shutil.rmtree(part, ignore_errors=True)  # what an earlier run left half done
                # the copy on disk stays as it is until the new one is unpacked whole beside it
                if not from_unitypackage(pkg, part) and os.path.isdir(live) and has_files(live):
                    raise RuntimeError(f"{u['filename']}: no models or textures in the new package, the copy on disk stays")
                swap_in(part, live, then=lambda: unchecked(index, g['slug']))
            finally:
                shutil.rmtree(part, ignore_errors=True)
                with contextlib.suppress(OSError):
                    os.remove(pkg)
        else:
            dest = os.path.join(raw, f, name[u['id']])
            fetch(g, u, dest)
            unchecked(index, g['slug'])
            # The old unpacked copy goes: the indexer unpacks the new archive, and only where no folder is. With it
            # goes what an earlier version kept of this upload under another name (see present), the file and its
            # unpacked copy, unless that name is another upload's now: left there, the pack would show both builds.
            was = slug(u['filename'])
            for old in [dest] if was.lower() in taken else [dest, os.path.join(raw, f, was)]:
                if old != dest and os.path.isfile(old):
                    os.remove(old)
                if (folder := unpacked(old)) and os.path.isdir(folder):
                    shutil.rmtree(folder)
        rec['files'][str(u['id'])] = {'md5': u.get('md5_hash'), 'filename': u['filename'], 'format': f}
        write_json(record_path(packs, g['slug']), rec)  # after each file: the record says what is on disk, also when the next one fails
    store_page(g, index)


def main(args):
    def opt(name):
        return args[args.index(name) + 1] if name in args else None
    if args == ['--self-check']:
        return _check()
    if args[:2] == ['login', '-']:
        k = sys.stdin.read().strip()
        me = api('/profile', k)
        if 'user' not in me:
            sys.exit('itch.io did not accept that key')
        store_key(k)
        print(f"signed in as {me['user'].get('username')}")
        return
    if args[:1] == ['unity-materials'] and len(args) == 3:  # unity-materials <package> <pack>/raw/unity: only the map
        tmp = args[2] + '.maps'
        os.makedirs(tmp, exist_ok=True)
        from_unitypackage(args[1], tmp)
        os.replace(os.path.join(tmp, 'materials.unity.json'), os.path.join(args[2], 'materials.unity.json'))
        shutil.rmtree(tmp)
        return
    if not args or args[0] != 'sync' or not opt('--packs') or not opt('--index'):
        sys.exit(__doc__)
    if '--download' not in args:
        return sync(args, opt)  # a plan changes nothing in the library: no lock
    os.makedirs(opt('--packs'), exist_ok=True)
    try:
        with held(opt('--packs'), 'itch.io sync'):  # taken before itch.io is asked anything: a busy library says so at once
            sync(args, opt)
    except Busy as e:
        log(e)
        sys.exit(3)


def sync(args, opt):
    packs, index = opt('--packs'), opt('--index')
    games = settle(free(opt('--free')) if opt('--free') else library(), packs)
    if opt('--only'):  # only the packs whose folder name holds this text (itch_<creator>_<title>_<id>)
        games = [g for g in games if opt('--only').lower() in g['slug'].lower()]
    skip = [a.lower() for i, a in enumerate(args) if i and args[i - 1] == '--skip']  # --skip <text>, any number of times
    games = [g for g in games if not any(t in g['slug'].lower() for t in skip)]
    if opt('--free'):
        # a free pack picked by hand is wanted, removed before or not, and comes off the removed list when it has
        # arrived: the list is read here, so one that cannot be read stops the run before anything is fetched
        gone = removed(packs)
        for g in games:
            g['removed'] = listed(gone, g['slug'], g['game']['id'])
    p = plan(games, packs)
    if not opt('--free'):
        p = without_removed(p, packs, log)
    log(f"{len(p['new'])} new, {len(p['updated'])} updated, {len(p['same'])} up to date")
    for r in p['new'][:20]:
        log(f"  new: {r['title']}")
    for r in p['updated'][:20]:
        log(f"  updated: {r['title']} ({r['build']})")
    if opt('--plan'):
        write_json(opt('--plan'), p)
    if '--download' not in args:
        return
    by = {g['slug']: g for g in games}
    changed, failed = [], []
    # A picked game whose files are all here and that is still on the removed list goes the same way as one that is
    # downloaded, with nothing left to fetch: its files arrived in a run that failed or was stopped after them (the
    # store page comes last), or a removal left them. Passed over as up to date, it would stay on the list for good.
    again = [r for r in p['same'] if by[r['slug']].get('removed')]
    for row in p['new'] + p['updated'] + again:
        log(f"DOWNLOAD {row['title']}")
        try:
            download(by[row['slug']], packs, index)
            # the indexer leaves alone every folder that is still on the removed list
            if opt('--free') and allow(packs, row['slug'], row['game']):
                log('  it was removed before: taken off the removed list')
            changed.append(row['slug'])
        except Exception as e:  # one game failing does not stop the others
            log(f"FAIL {row['title']}: {e}")
            failed.append({'title': row['title'], 'slug': row['slug'], 'error': (str(e) or type(e).__name__)[:300]})
    if opt('--changed'):
        write_whole(opt('--changed'), ''.join(c + '\n' for c in changed))
    if opt('--failed'):
        write_json(opt('--failed'), failed)
    log(f'SYNC DONE {len(changed)} downloaded, {len(failed)} failed')


def _check():
    """The tool against stand-ins for itch.io, curl and the disk, in a made-up library: the redirect rule, renamed
    games, a record that cannot be read, upload names that do not make a file name, packs from before the names
    were made that way, the unpacking and download limits, packages cut short, the swap of a Unity copy under
    failures, the disk space check, the lock, the failure report, and free games that were removed and are picked
    again."""
    import email.message, hashlib, io, tempfile, urllib.response, zipfile
    g = globals()
    saved = {k: g[k] for k in ('STAGE', 'UNPACK_TOTAL', 'UNPACK_ENTRY', 'UNPACK_COUNT', 'curl', 'download_url', 'store_page',
                               'library', 'free', 'free_bytes', 'log', 'names')}
    served, said, calls = {}, [], []

    def fake_curl(url, out, cap):
        data = served[int(url.rsplit('/', 1)[1])]
        calls.append(url)
        if isinstance(data, int):
            return data, 'the stand-in fails'
        with open(out, 'wb') as f:
            f.write(data)
        return 0, ''

    def upload(uid, name, data, **more):
        served[uid] = data
        return dict({'id': uid, 'filename': name, 'size': len(data), 'md5_hash': hashlib.md5(data).hexdigest()}, **more)

    def game(gid, title, *uploads):
        return {'game': {'id': gid, 'title': title, 'url': 'https://maker.itch.io/x'}, 'key': None, 'acquired': '', 'creator': 'Maker',
                'uploads': list(uploads), 'slug': f'itch_Maker_{short(title)}_{gid}'}

    def package(*files, before=(), pax=None):
        """A .unitypackage: <guid>/asset and <guid>/pathname for each (path, bytes), after the entries of the tar
        format's own kinds in before, each a (type, bytes). pax: records every entry gets in an extended header of
        its own."""
        out = io.BytesIO()
        with tarfile.open(fileobj=out, mode='w:gz') as t:
            for kind, b in before:
                m = tarfile.TarInfo('x')
                m.type, m.size = kind, len(b)
                t.addfile(m, io.BytesIO(b))
            for i, (path, data) in enumerate(files):
                for kind, b in (('asset', data), ('pathname', path.encode())):
                    m = tarfile.TarInfo(f'{i:032x}/{kind}')
                    m.size, m.pax_headers = len(b), pax or {}
                    t.addfile(m, io.BytesIO(b))
        return out.getvalue()

    def fails(what, f, *a):
        try:
            f(*a)
        except Exception as e:
            assert what in str(e) or what in type(e).__name__, (what, repr(e))
            return
        raise AssertionError(f'{what}: went through')

    def tree(folder):
        return sorted(os.path.relpath(os.path.join(d, f), folder).replace(os.sep, '/') for d, _, files in os.walk(folder) for f in files)

    base = os.path.expanduser('~/.cache/asset-shelf/scratch')
    os.makedirs(base, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=base, prefix='itch-check-') as tmp:
        packs, index = os.path.join(tmp, 'packs'), os.path.join(tmp, 'index')
        os.makedirs(packs)
        g.update(STAGE=os.path.join(tmp, 'staging'), curl=fake_curl, download_url=lambda gm, u: f"https://files.invalid/{u['id']}",
                 store_page=lambda gm, ix: None, free_bytes=lambda path: 1 << 50, log=lambda *a: said.append(' '.join(map(str, a))))
        try:
            # the API key is not sent on to another host
            class Fake(urllib.request.HTTPSHandler):
                def __init__(self, to):
                    super().__init__()
                    self.to, self.seen = to, []

                def https_open(self, req):
                    self.seen.append((req.full_url, req.get_header('Authorization')))
                    h = email.message.Message()
                    if len(self.seen) == 1:
                        h['Location'] = self.to
                    r = urllib.response.addinfourl(io.BytesIO(b'{}'), h, req.full_url, 302 if len(self.seen) == 1 else 200)
                    r.msg = 'stand-in'
                    return r
            ask = lambda: urllib.request.Request(API + '/profile', headers={'Authorization': 'Bearer secret'})
            for to in ('https://elsewhere.invalid/x', 'http://api.itch.io/x', 'https://api.itch.io.elsewhere.invalid/x', 'https://api.itch.io:8443/x'):
                f = Fake(to)
                fails('another address', api_open, ask(), f)
                assert f.seen == [(API + '/profile', 'Bearer secret')], f.seen  # the second request was never made
            f = Fake(API + '/moved')
            api_open(ask(), f)
            assert f.seen[1] == (API + '/moved', 'Bearer secret'), f.seen

            # JSON is there whole or not at all
            p = os.path.join(tmp, 'x.json')
            write_json(p, {'a': 1})
            fails('TypeError', write_whole, p, 123)
            assert json.load(open(p)) == {'a': 1} and sorted(os.listdir(tmp)) == ['packs', 'x.json'], os.listdir(tmp)

            # a renamed game stays in its folder; a removed one stays out under its new name
            zip1 = upload(70, 'crates_fbx.zip', b'first build')
            old = os.path.join(packs, 'itch_Maker_Old_Name_7')
            os.makedirs(os.path.join(old, 'raw', 'fbx'))
            open(os.path.join(old, 'raw', 'fbx', 'crates_fbx.zip'), 'wb').write(b'first build')
            # A record that is there but cannot be read does not become "has today's version": the pack counts as
            # updated and the record is left alone. Only a pack without one gets it built from its files.
            was = dict(game(7, 'Old Name', zip1), slug='itch_Maker_Old_Name_7')
            for bad in ('{"game": 7, "fil', '[]', '{"game": 7, "files": {"70": "x"}}'):
                open(os.path.join(old, 'itch.json'), 'w').write(bad)
                assert known(packs, was, [(zip1, 'fbx')]) == {'game': 7, 'files': {}} and 'cannot be read' in said.pop(), bad
                assert [r['slug'] for r in plan([was], packs)['updated']] == ['itch_Maker_Old_Name_7'] and not plan([was], packs)['same']
                assert open(os.path.join(old, 'itch.json')).read() == bad
            del said[:]
            os.remove(os.path.join(old, 'itch.json'))
            assert known(packs, was, [(zip1, 'fbx')])['files']['70']['md5'] == zip1['md5_hash']
            assert json.load(open(os.path.join(old, 'itch.json')))['game'] == 7 and plan([was], packs)['same']
            json.dump({'itch_Maker_Gone_8': {'title': 'Gone', 'game': 8, 'removed': '2026-01-01'}}, open(os.path.join(packs, 'removed.json'), 'w'))
            games = settle([game(7, 'New Name', zip1), game(8, 'Gone Deluxe', upload(80, 'gone_fbx.zip', b'x')), game(9, 'Fresh', upload(90, 'fresh_fbx.zip', b'y'))], packs)
            assert [x['slug'] for x in games] == ['itch_Maker_Old_Name_7', 'itch_Maker_Gone_Deluxe_8', 'itch_Maker_Fresh_9'] and 'renamed' in said[0], said
            pl = without_removed(plan(games, packs), packs, log)
            assert [r['slug'] for r in pl['same']] == ['itch_Maker_Old_Name_7'] and [r['slug'] for r in pl['new']] == ['itch_Maker_Fresh_9'], pl
            games[0]['uploads'] = [upload(70, 'crates_fbx.zip', b'second build')]
            assert [r['slug'] for r in plan(games, packs)['updated']] == ['itch_Maker_Old_Name_7']
            download(games[0], packs, index)
            assert open(os.path.join(old, 'raw', 'fbx', 'crates_fbx.zip'), 'rb').read() == b'second build' and not os.path.exists(os.path.join(packs, 'itch_Maker_New_Name_7'))
            assert plan(games, packs)['same'] and not [x for x in os.listdir(packs) if x.startswith('itch_') and x != 'itch_Maker_Old_Name_7']

            # An upload's name does not always make a file name: with no Latin letter before its ending it came out
            # as ".zip", and the "old unpacked copy" deleted after the download was then the format folder itself,
            # with every file of the game in it. Such a file gets a stem, a long name keeps its ending, an ordinary
            # name stays as it always was, and two uploads that come out as one name are kept apart.
            for same in ('crates_fbx.zip', 'Stone Kit (FBX).zip', 'a .zip', 'tree.FBX', 'kit.z01', 'fbx'):
                assert leaf(same) == slug(same), (same, leaf(same))
            for name, want in (('\u6a21\u578b.zip', 'x.zip'), ('..7z', 'x.7z'), ('.fbx', 'x.fbx'), ('L' * 97 + '.zip', 'L' * 86 + '.zip'),
                               ('\u6a21\u578b.Z01', 'x.Z01')):
                assert leaf(name) == want and len(want) <= 90, (name, leaf(name))
            # The ending is the one the name has on disk. Behind a line break (or anything else that is dropped) it
            # was not seen: such a name was kept as an archive, came out as "..zip" or "...zip", and its "old unpacked
            # copy" was then the format folder or the whole raw folder. What is kept as an archive is now named so
            # that the indexer unpacks it, into a folder of its own.
            for name, want in (('.\u6a21\u578b.zip\n', 'x.zip'), ('\u6a21.\u578b..zip\n', 'x.zip'), ('\u6a21\u578b.zip\n', 'x.zip'), ('kit.zip\n', 'kit.zip'),
                               ('kit.7z \u6a21', 'kit.7z'), ('...', 'x'), ('', 'x'), ('\n', 'x'), ('. .zip', '._.zip'), ('kit_fbx.zip\r\n', 'kit_fbx.zip')):
                assert leaf(name) == want and fmt(name) == ('fbx' if 'fbx' in name else 'other' if '.' in want else None), (name, leaf(name), fmt(name))
            for parts in ((a, b, c, d) for a in ('', '.', '..', 'kit', '\u6a21') for b in ('', '.', '\u578b', ' ') for c in ('', '.zip', '.7z', '.rar', '.z01', '.fbx')
                          for d in ('', '\n', ' ', '\u6a21', '.', '\t(1)')):
                name = ''.join(parts)
                kept, folder = leaf(name), unpacked(os.path.join('raw', 'other', leaf(name)))
                assert kept.strip('.') and os.path.splitext(kept)[0].strip('.') and kept == os.path.basename(kept) and not re.search(r'\s', kept), (name, kept)
                assert fmt(name) != 'other' or re.search(r'\.(zip|7z|rar|z\d\d)\Z', kept.lower()), (name, kept)
                assert not re.search(r'\.(zip|7z|rar)\Z', kept.lower()) or os.path.dirname(folder) == os.path.join('raw', 'other') and os.path.basename(folder).strip('.'), (name, kept, folder)
            for no_folder in ('.zip', '..zip', '...zip', '.7z', '..rar', 'kit.z01', 'kit.fbx', 'kit'):  # whatever a file is called
                assert unpacked(os.path.join('raw', 'other', no_folder)) is None, no_folder
            assert [unpacked(os.path.join('o', n)) for n in ('kit.zip', 'Kit.7Z', '.kit.rar')] == [os.path.join('o', n) for n in ('kit', 'Kit', '.kit')]
            # a line of progress is one line, whatever an upload is called: the app reads the lines by their start
            text = io.StringIO()
            with contextlib.redirect_stdout(text):
                saved['log']('  kit.zip\nFAIL a pack\r\nSYNC DONE', 7)
            assert text.getvalue().count('\n') == 1 and text.getvalue().endswith('  kit.zip FAIL a pack SYNC DONE 7\n'), text.getvalue()
            mixed = game(3, 'Mixed', upload(30, 'kit.zip', b'kit one'), upload(31, '\u6a21\u578b.zip', b'models'),
                         upload(32, '\u041c\u043e\u0434\u0435\u043b\u0438.zip', b'more models'))
            assert names(wanted(mixed['uploads'])) == {30: 'kit.zip', 31: 'x_31.zip', 32: 'x_32.zip'}, names(wanted(mixed['uploads']))
            assert names([(upload(1, 'Set.zip', b''), 'other'), (upload(2, 'set.zip', b''), 'other')]) == {1: 'Set_1.zip', 2: 'set_2.zip'}
            # also when a third upload is named like one of those with its id
            assert names([(upload(1, 'Set.zip', b''), 'other'), (upload(2, 'set.zip', b''), 'other'), (upload(3, 'SET_1.zip', b''), 'other')]) \
                == {1: 'Set_1.zip', 2: 'set_2.zip', 3: 'SET_1_3.zip'}
            other = os.path.join(packs, mixed['slug'], 'raw', 'other')
            for left in ('kit', 'x_31', 'x_32'):  # as the indexer left them after an earlier download
                os.makedirs(os.path.join(other, left))
                open(os.path.join(other, left, 'old.png'), 'wb').write(b'old')
            download(mixed, packs, index)
            assert tree(other) == ['kit.zip', 'x_31.zip', 'x_32.zip'], tree(other)  # each archive there, its old unpacked copy gone
            assert [open(os.path.join(other, n), 'rb').read() for n in tree(other)] == [b'kit one', b'models', b'more models']
            assert plan([mixed], packs)['same']
            os.makedirs(os.path.join(other, 'x_32'))
            open(os.path.join(other, 'x_32', 'new.png'), 'wb').write(b'unpacked')
            mixed['uploads'][1] = upload(31, '\u6a21\u578b.zip', b'models, second build')
            download(mixed, packs, index)  # an update of one of them leaves the others, and what was unpacked of them
            assert tree(other) == ['kit.zip', 'x_31.zip', 'x_32.zip', 'x_32/new.png'], tree(other)
            assert open(os.path.join(other, 'x_31.zip'), 'rb').read() == b'models, second build' and plan([mixed], packs)['same']
            shutil.rmtree(os.path.join(packs, mixed['slug']))
            # The names with a line break, beside an ordinary upload: all three are kept, each under a name of its own.
            # And whatever a file is called, deleting its old unpacked copy never takes anything else: the same game
            # once more with the names as they were before (names() switched off), which emptied the format folder.
            # An archive of another kind loses its old unpacked copy too: the indexer unpacks only where no folder is.
            odd = game(4, 'Odd', upload(40, 'kit.zip', b'kit'), upload(41, '.\u6a21\u578b.zip\n', b'one'), upload(42, '\u6a21.\u578b..zip\n', b'two'),
                       upload(43, '\u6a21\u578b.zip\n', b'three'), upload(44, 'more.7z', b'more'))
            other = os.path.join(packs, odd['slug'], 'raw', 'other')
            for left in ('kit', 'more'):
                os.makedirs(os.path.join(other, left))
                open(os.path.join(other, left, 'old.png'), 'wb').write(b'old')
            download(odd, packs, index)
            assert tree(other) == ['kit.zip', 'more.7z', 'x_41.zip', 'x_42.zip', 'x_43.zip'], tree(other)
            assert [open(os.path.join(other, n), 'rb').read() for n in tree(other)] == [b'kit', b'more', b'one', b'two', b'three'] and plan([odd], packs)['same']
            shutil.rmtree(os.path.join(packs, odd['slug']))
            g['names'] = lambda keep: {u['id']: slug(u['filename']) for u, _ in keep}
            assert sorted(names(wanted(odd['uploads'])).values()) == ['...zip', '..zip', '.zip', 'kit.zip', 'more.7z']
            download(odd, packs, index)
            g['names'] = saved['names']
            assert tree(other) == ['...zip', '..zip', '.zip', 'kit.zip', 'more.7z'] and tree(os.path.join(packs, odd['slug']))[0] == 'itch.json', tree(os.path.join(packs, odd['slug']))
            shutil.rmtree(os.path.join(packs, odd['slug']))

            # Packs from before the names were made this way. Where an upload's file name is not the one it had then,
            # the pack may have lost files and still record them, so its record is believed only for the files that
            # are on disk under the name they have now: the others are fetched again, and what was kept under the old
            # name goes, the file and its unpacked copy. Laid out here as the earlier version and the indexer left them.
            def before(gm, on_disk):
                folder = os.path.join(packs, gm['slug'], 'raw', 'other')
                for path, data in on_disk:
                    os.makedirs(os.path.dirname(os.path.join(folder, path)), exist_ok=True)
                    open(os.path.join(folder, path), 'wb').write(data)
                os.makedirs(folder, exist_ok=True)
                write_json(record_path(packs, gm['slug']), {'game': gm['game']['id'], 'files': {
                    str(u['id']): {'md5': u['md5_hash'], 'filename': u['filename'], 'format': 'other'} for u in gm['uploads']}})
                return folder
            # two uploads whose names differ only in their case: whole on a disk that tells them apart, one file on
            # one that does not. Either way the pack ends with both, and without the old ones beside them.
            case = game(21, 'Case', upload(210, 'Kit.zip', b'first'), upload(211, 'kit.zip', b'second'))
            other = before(case, [('Kit.zip', b'first'), ('Kit/old.png', b'old'), ('kit.zip', b'second'), ('kit/old.png', b'old')])
            case['uploads'][1] = upload(211, 'kit.zip', b'second, new build')
            # two uploads of one name: the second was written over the first, which the record still has
            twice = game(22, 'Twice', upload(220, 'Pack.zip', b'first'), upload(221, 'Pack.zip', b'second'))
            before(twice, [('Pack.zip', b'second'), ('Pack/old.png', b'old')])
            # a name without a Latin letter: the format folder was deleted with the other upload in it; and a name
            # too long to keep whole, which was cut through its ending
            emptied = game(23, 'Emptied', upload(230, 'kit.zip', b'kit'), upload(231, '\u6a21\u578b.zip', b'models'), upload(232, 'L' * 97 + '.zip', b'long'))
            before(emptied, [('L' * 90, b'long')])
            # ordinary names: a pack that was emptied on purpose stays as it is, its record is taken at its word
            plain = game(24, 'Plain', upload(240, 'kit.zip', b'kit'), upload(241, 'walls.zip', b'walls'))
            before(plain, [])
            old_packs = [case, twice, emptied, plain]
            del said[:]
            pl = plan(old_packs, packs)
            assert [r['title'] for r in pl['updated']] == ['Case', 'Twice', 'Emptied'] and [r['title'] for r in pl['same']] == ['Plain'], pl
            assert len(said) == 3 and all('not on disk under the name' in line for line in said), said  # the plan names them
            n = len(calls)
            for gm in old_packs:
                download(gm, packs, index)
            assert len(calls) == n + 7, calls[n:]  # nothing of the plain pack
            for gm, want in ((case, {'Kit_210.zip': b'first', 'kit_211.zip': b'second, new build'}), (twice, {'Pack_220.zip': b'first', 'Pack_221.zip': b'second'}),
                             (emptied, {'kit.zip': b'kit', 'x.zip': b'models', 'L' * 86 + '.zip': b'long'}), (plain, {})):
                folder = os.path.join(packs, gm['slug'], 'raw', 'other')
                assert {n: open(os.path.join(folder, n), 'rb').read() for n in tree(folder)} == want, (gm['game']['title'], tree(folder))
                assert plan([gm], packs)['same'], gm['game']['title']
                shutil.rmtree(os.path.join(packs, gm['slug']))
            # the name an upload had before can be the name another one has now (here: a long name as it was cut
            # then): that file is the other upload's and stays
            long = game(25, 'Long', upload(250, 'f' * 87 + 'fbx', b'no ending'), upload(251, 'f' * 87 + 'fbx.zip', b'archive'))
            assert slug(long['uploads'][1]['filename']) == names(wanted(long['uploads']))[250] == 'f' * 87 + 'fbx'
            download(long, packs, index)
            assert tree(os.path.join(packs, long['slug'], 'raw', 'fbx')) == ['f' * 86 + '.zip', 'f' * 87 + 'fbx'] and plan([long], packs)['same']
            shutil.rmtree(os.path.join(packs, long['slug']))

            # downloads: curl gets a ceiling, and a file that is not what itch.io says is not kept
            argv = []
            curl_real = saved['curl']
            curl_real('https://files.invalid/f', 'out', 5, run=lambda a, **k: argv.extend(a) or subprocess.CompletedProcess(a, 0, '', ''))
            assert argv[argv.index('--max-filesize') + 1] == '5' and argv[argv.index('--proto') + 1] == '=https', argv
            dest = os.path.join(tmp, 'dl', 'f.zip')
            served[1] = b'longer than said'
            fails('bytes came', fetch, None, {'id': 1, 'filename': 'f.zip', 'size': 3, 'md5_hash': None}, dest)
            fails('MD5', fetch, None, {'id': 1, 'filename': 'f.zip', 'size': 16, 'md5_hash': '0' * 32}, dest)
            served[1] = 63
            fails('larger than', fetch, None, {'id': 1, 'filename': 'f.zip', 'size': 3}, dest)
            n = len(calls)
            fails('GB one file may be', fetch, None, {'id': 1, 'filename': 'f.zip', 'size': MAX_DOWNLOAD + 1}, dest)
            assert len(calls) == n and os.listdir(os.path.dirname(dest)) == []

            # a .unitypackage: only models and textures, nothing outside the folder, a path read to its cap, the limits
            good = package(('Assets/M/tree.fbx', b'mesh'), ('Assets/M/bark.png', b'pic'), ('../../out.png', b'no'), ('Assets/run.cs', b'no'),
                           ('Assets/' + 'd/' * 3000 + 'deep.png', b'no'))
            open(os.path.join(tmp, 'good.unitypackage'), 'wb').write(good)
            un = os.path.join(tmp, 'un')
            assert from_unitypackage(os.path.join(tmp, 'good.unitypackage'), un) == 2
            assert tree(un) == ['Assets/M/bark.png', 'Assets/M/tree.fbx', 'materials.unity.json'] and not os.path.exists(os.path.join(tmp, 'out.png')), tree(un)
            for limit, low in (('UNPACK_COUNT', 9), ('UNPACK_ENTRY', 3), ('UNPACK_TOTAL', 100)):
                g[limit] = low
                fails('unpacking limit', from_unitypackage, os.path.join(tmp, 'good.unitypackage'), un + '2')
                g[limit] = saved[limit]
            # What the tar reader itself would hold in memory, before the loop above sees an entry, has limits too: one
            # extended header, the global headers together, a sparse file's map.
            big, sparse10 = bytes(UNPACK_HEADER + 1), b'22 GNU.sparse.major=1\n22 GNU.sparse.minor=0\n'
            for what, before in (('extended header', [(tarfile.XHDTYPE, big)]), ('extended header', [(tarfile.GNUTYPE_LONGNAME, big)]),
                                 ('extended header', [(tarfile.XGLTYPE, big[:len(big) // 2 + 1])] * 2),
                                 ('sparse file', [(tarfile.GNUTYPE_SPARSE, b'')]), ('sparse file', [(tarfile.XHDTYPE, sparse10)])):
                open(os.path.join(tmp, 'odd.unitypackage'), 'wb').write(package(('Assets/a.fbx', b'mesh'), before=before))
                fails(what, from_unitypackage, os.path.join(tmp, 'odd.unitypackage'), un + '2')
            # A run of such headers before one entry is held in memory together: headers that are each under the cap
            # but not together, or just many small ones (which also ran the tar reader out of stack), are refused.
            fine = (tarfile.XHDTYPE, b'16 comment=fine\n')
            for before in ([(tarfile.GNUTYPE_LONGNAME, bytes(UNPACK_HEADER // 2))] * 3, [(tarfile.XHDTYPE, b'%d comment=%s\n' % (UNPACK_HEADER // 2, b'c' * (UNPACK_HEADER // 2 - 16)))] * 3,
                           [(tarfile.GNUTYPE_LONGNAME, b'name\0')] * (UNPACK_HEADERS + 1), [fine] * (UNPACK_HEADERS + 1), [(tarfile.GNUTYPE_LONGNAME, b'name\0')] * 3000):
                open(os.path.join(tmp, 'odd.unitypackage'), 'wb').write(package(('Assets/a.fbx', b'mesh'), before=before))
                fails('extended header', from_unitypackage, os.path.join(tmp, 'odd.unitypackage'), un + '2')
            # an ordinary one is read: a header or a short run of them, and a package where every entry has its own
            # (together far over the allowance of one run: each entry starts a new one)
            assert 8 * (UNPACK_HEADER // 3) > 2 * UNPACK_HEADER and UNPACK_HEADERS >= 3
            for count, odd in ((1, package(('Assets/a.fbx', b'mesh'), before=[fine])), (1, package(('Assets/a.fbx', b'mesh'), before=[fine] * UNPACK_HEADERS)),
                               (4, package(*((f'Assets/m{i}.fbx', b'mesh') for i in range(4)), pax={'comment': 'c' * (UNPACK_HEADER // 3)}))):
                open(os.path.join(tmp, 'odd.unitypackage'), 'wb').write(odd)
                shutil.rmtree(un + '2')
                assert from_unitypackage(os.path.join(tmp, 'odd.unitypackage'), un + '2') == count
            shutil.rmtree(un + '2')

            # a Unity copy is swapped only for a whole new one: every failure on the way leaves the old copy as it was
            pk = os.path.join(packs, 'itch_Maker_Trees_5')
            live = os.path.join(pk, 'raw', 'unity')
            os.makedirs(os.path.join(live, 'Assets'))
            open(os.path.join(live, 'Assets', 'old.fbx'), 'wb').write(b'old mesh')
            json.dump({'game': 5, 'files': {'50': {'md5': 'before', 'filename': 'trees.unitypackage', 'format': 'unity'}}}, open(os.path.join(pk, 'itch.json'), 'w'))

            # (the pack was scanned: its verdict stands while it holds the files that were scanned)
            verdict = os.path.join(index, 'itch_Maker_Trees_5', 'safety.json')
            os.makedirs(os.path.dirname(verdict), exist_ok=True)
            open(verdict, 'w').write('{"level": "ok", "complete": true, "findings": []}')

            def untouched(why):
                assert tree(os.path.join(pk, 'raw')) == ['unity/Assets/old.fbx'], (why, tree(pk))
                assert os.path.exists(verdict), why
                assert json.load(open(os.path.join(pk, 'itch.json')))['files']['50']['md5'] == 'before', why
                assert not os.path.exists(STAGE) or os.listdir(STAGE) == [], why
            trees = lambda data: game(5, 'Trees', upload(50, 'trees.unitypackage', data))
            # A package cut short on the way, with no MD5 and no size from itch.io to notice it by: refused wherever
            # the cut falls (tarfile alone ends without a word when it falls in a header).
            many = package(*((f'Assets/m{i}.fbx', hashlib.md5(b'%d' % i).digest() + bytes(600)) for i in range(8)))
            for cut in range(len(many)):
                fails('cut short or damaged', download, game(5, 'Trees', upload(50, 'trees.unitypackage', many[:cut], size=None, md5_hash=None)), packs, index)
                untouched(f'a package cut short at {cut} of {len(many)}')
            fails('no models or textures', download, trees(package(('Assets/run.cs', b'code'))), packs, index)
            untouched('an empty package')
            g['UNPACK_COUNT'] = 3
            fails('unpacking limit', download, trees(good), packs, index)
            g['UNPACK_COUNT'] = saved['UNPACK_COUNT']
            untouched('a package past the limits')
            gm = trees(good)
            served[50] = 22
            fails('curl 22', download, gm, packs, index)
            untouched('a download that fails')
            g['free_bytes'] = lambda path: FREE_MARGIN
            n = len(calls)
            fails('not enough disk space', download, trees(good), packs, index)
            fails('not enough disk space', download, game(6, 'Big', upload(60, 'big_fbx.zip', b'12345')), packs, index)
            assert len(calls) == n and not os.path.exists(os.path.join(packs, 'itch_Maker_Big_6'))  # stopped before anything was fetched
            g['free_bytes'] = lambda path: 1 << 50
            untouched('a full disk')
            new = os.path.join(pk, 'raw', 'unity.part')
            os.makedirs(new)
            open(os.path.join(new, 'new.fbx'), 'wb').write(b'new mesh')

            def breaks_on_new(a, b):
                if a == new:
                    raise OSError('the stand-in cannot move the new copy in')
                os.rename(a, b)
            fails('cannot move', swap_in, new, live, breaks_on_new)
            shutil.rmtree(new)
            untouched('a swap that fails half way')
            os.rename(live, live + '.old')  # as left by a run that died between the two moves
            download(trees(good), packs, index)
            assert tree(os.path.join(pk, 'raw')) == ['unity/Assets/M/bark.png', 'unity/Assets/M/tree.fbx', 'unity/materials.unity.json'], tree(pk)
            assert not os.path.exists(verdict)  # the new copy is in: what was said of the old one is gone
            assert json.load(open(os.path.join(pk, 'itch.json')))['files']['50']['md5'] == hashlib.md5(good).hexdigest() and os.listdir(STAGE) == []
            os.makedirs(live + '.old')  # as left by a run that died after them
            mend(live)
            assert os.listdir(os.path.join(pk, 'raw')) == ['unity']

            # a whole run: one pack fails, the others go through; the report, the lock, the exit code
            lib = [game(1, 'Fine', upload(10, 'fine_fbx.zip', b'fine')), game(2, 'Broken', upload(20, 'broken_fbx.zip', b'x'))]
            served[20] = 22
            g['library'] = lambda: calls.append('library') or [dict(x) for x in lib]
            out = {k: os.path.join(tmp, k) for k in ('plan', 'changed', 'failed')}
            run = ['sync', '--packs', packs, '--index', index, '--plan', out['plan'], '--changed', out['changed'], '--failed', out['failed']]
            main(run + ['--download'])  # ends without an exit code although a pack failed
            report = json.load(open(out['failed']))
            assert [(r['title'], r['slug']) for r in report] == [('Broken', 'itch_Maker_Broken_2')] and 'curl 22' in report[0]['error'], report
            assert open(out['changed']).read() == 'itch_Maker_Fine_1\n' and tree(os.path.join(packs, 'itch_Maker_Fine_1')) == ['itch.json', 'raw/fbx/fine_fbx.zip']
            assert not os.path.exists(os.path.join(packs, '.shelf-lock')) and not [f for _, _, fs in os.walk(tmp) for f in fs if f.endswith('.part')]
            served[20] = b'x'
            # (both were scanned since) a pack that is up to date keeps its verdict; so does one whose new file does
            # not arrive; one whose file was replaced loses it, with no index run needed for that
            verdicts = {n: os.path.join(index, n, 'safety.json') for n in ('itch_Maker_Fine_1', 'itch_Maker_Broken_2')}
            for v in verdicts.values():
                os.makedirs(os.path.dirname(v), exist_ok=True)
                open(v, 'w').write('{"level": "ok", "complete": true, "findings": []}')
            main(run + ['--download'])
            assert json.load(open(out['failed'])) == [] and open(out['changed']).read() == 'itch_Maker_Broken_2\n'
            assert os.path.exists(verdicts['itch_Maker_Fine_1']) and not os.path.exists(verdicts['itch_Maker_Broken_2'])
            lib[0] = game(1, 'Fine', upload(10, 'fine_fbx.zip', b'finer'))
            served[10] = 22
            main(run + ['--download'])
            assert [r['slug'] for r in json.load(open(out['failed']))] == ['itch_Maker_Fine_1'] and os.path.exists(verdicts['itch_Maker_Fine_1'])
            lib[0] = game(1, 'Fine', upload(10, 'fine_fbx.zip', b'finer'))
            main(run + ['--download'])
            assert open(out['changed']).read() == 'itch_Maker_Fine_1\n' and not os.path.exists(verdicts['itch_Maker_Fine_1'])
            assert open(os.path.join(packs, 'itch_Maker_Fine_1', 'raw', 'fbx', 'fine_fbx.zip'), 'rb').read() == b'finer'

            # Free games that were removed from the library and are picked again by hand (--free), in a library of
            # their own: each is downloaded and comes off the removed list, also one that was removed under an earlier
            # name, and index_library.py, started as the app starts it after a download, then indexes them. (Left on
            # the list, their folders are passed over by the indexer for good.) One whose download fails stays on the
            # list, and so do the others.
            # Two more are on the list with their files in the library. Roof: its files arrive and the run then fails
            # at its store page (the same as a run stopped there); picked again it is "up to date", and was passed
            # over with its folder still listed. Shed: a removal that did not get to its end left its record, but not
            # its file, which is fetched again. Both come off the list, are named in --changed and are indexed.
            def tiles(name):
                z = io.BytesIO()
                with zipfile.ZipFile(z, 'w') as f:
                    f.writestr(name + '/floor.png', b'not much of a picture')
                return z.getvalue()
            picked = [game(11, 'Tiles', upload(110, 'tiles.zip', tiles('tiles'))), game(12, 'Lost', upload(120, 'lost.zip', b'x')),
                      game(13, 'Walls', upload(130, 'walls.zip', tiles('walls'))), game(15, 'Roof', upload(150, 'roof.zip', tiles('roof'))),
                      game(16, 'Shed', upload(160, 'shed.zip', tiles('shed')))]
            served[120] = 22
            g['free'] = lambda listing: [dict(x) for x in picked]
            pages, no_page = [], [15]

            def page(gm, ix):
                pages.append(gm['game']['id'])
                if gm['game']['id'] in no_page:
                    no_page.remove(gm['game']['id'])
                    raise OSError('the stand-in cannot write the store page')
            g['store_page'] = page
            gone = {'itch_Maker_Tiles_11': {'title': 'Tiles', 'game': 11}, 'itch_Maker_Lost_12': {'title': 'Lost', 'game': 12},
                    'itch_Maker_Fences_13': {'title': 'Fences', 'game': '13'}, 'Other_Pack_9': {'title': 'Other', 'listing': 'L9'},
                    'itch_Maker_Roof_15': {'title': 'Roof', 'game': 15}, 'itch_Maker_Shed_16': {'title': 'Shed', 'game': 16}}
            packs2, index2 = os.path.join(tmp, 'free', 'packs'), os.path.join(tmp, 'free', 'index')
            os.makedirs(os.path.join(packs2, 'itch_Maker_Shed_16', 'raw', 'other'))
            write_json(record_path(packs2, 'itch_Maker_Shed_16'), {'game': 16, 'files': {'160': {'md5': picked[4]['uploads'][0]['md5_hash'], 'filename': 'shed.zip', 'format': 'other'}}})
            json.dump(gone, open(os.path.join(packs2, 'removed.json'), 'w'))
            listed_now = lambda: sorted(json.load(open(os.path.join(packs2, 'removed.json'))))
            pick = ['sync', '--packs', packs2, '--index', index2, '--free', os.path.join(tmp, 'pages.txt'), '--changed', out['changed'], '--failed', out['failed']]
            del said[:]
            main(pick + ['--download'])
            first = open(out['changed']).read()
            assert first == 'itch_Maker_Tiles_11\nitch_Maker_Walls_13\nitch_Maker_Shed_16\n', first
            assert [r['slug'] for r in json.load(open(out['failed']))] == ['itch_Maker_Lost_12', 'itch_Maker_Roof_15']
            assert json.load(open(os.path.join(packs2, 'removed.json'))) == {k: gone[k] for k in ('itch_Maker_Lost_12', 'Other_Pack_9', 'itch_Maker_Roof_15')}
            assert sum('taken off the removed list' in line for line in said) == 3, said
            assert tree(os.path.join(packs2, 'itch_Maker_Roof_15')) == ['itch.json', 'raw/other/roof.zip'] and tree(os.path.join(packs2, 'itch_Maker_Shed_16')) == ['itch.json', 'raw/other/shed.zip']
            # picked again: only Roof has anything left to do, and nothing of it is fetched a second time
            n, was = len(calls), len(pages)
            del said[:]
            main(pick + ['--download'])
            assert open(out['changed']).read() == 'itch_Maker_Roof_15\n' and [r['slug'] for r in json.load(open(out['failed']))] == ['itch_Maker_Lost_12']
            assert listed_now() == ['Other_Pack_9', 'itch_Maker_Lost_12'] and calls[n:] == ['https://files.invalid/120'] and pages[was:] == [15], (listed_now(), calls[n:], pages[was:])
            assert any('1 new, 0 updated, 4 up to date' in line for line in said) and sum('taken off the removed list' in line for line in said) == 1, said
            n = len(calls)
            main(pick + ['--download'])  # and a third time there is nothing to do for it either
            assert open(out['changed']).read() == '' and calls[n:] == ['https://files.invalid/120'] and listed_now() == ['Other_Pack_9', 'itch_Maker_Lost_12']
            g['store_page'] = lambda gm, ix: None
            write_whole(out['changed'], first + 'itch_Maker_Roof_15\n')  # the app's waiting list: what the runs named
            ran = subprocess.run([sys.executable, '-I', os.path.join(os.path.dirname(os.path.abspath(__file__)), 'index_library.py'), '--kind', 'raw',
                                  '--redo', out['changed'], '--order', out['changed'], '--limit', '4', '--packs', packs2, '--index', index2,
                                  '--host', os.path.join(tmp, 'host', 'host')], capture_output=True, text=True, timeout=600,
                                 env={k: v for k, v in os.environ.items() if k != 'SHELF_LOCK_PID'})
            assert ran.returncode == 0 and 'INDEX LIBRARY DONE 4 indexed, 0 failed' in ran.stdout, (ran.returncode, ran.stdout, ran.stderr)
            for pack, folder in (('itch_Maker_Tiles_11', 'other/tiles/tiles'), ('itch_Maker_Walls_13', 'other/walls/walls'), ('itch_Maker_Roof_15', 'other/roof/roof'),
                                 ('itch_Maker_Shed_16', 'other/shed/shed')):
                assert [a['path'] for a in json.load(open(os.path.join(index2, pack, 'index.json')))['assets']] == [folder], ran.stdout
            # a removed list that cannot be read stops such a run before anything is fetched
            open(os.path.join(packs2, 'removed.json'), 'w').write('{broken')
            picked.append(game(14, 'More', upload(140, 'more.zip', b'more')))
            n = len(calls)
            fails('JSONDecodeError', main, pick + ['--download'])
            assert len(calls) == n and not os.path.exists(os.path.join(packs2, 'itch_Maker_More_14'))
            json.dump({'host': 'another computer', 'pid': 1, 'what': 'index', 'since': time.time()}, open(os.path.join(packs, '.shelf-lock'), 'w'))
            n = len(calls)
            try:
                main(run + ['--download'])
                raise AssertionError('a busy library must stop the download')
            except SystemExit as e:
                assert e.code == 3 and len(calls) == n and 'in use' in said[-1], (e.code, said[-1])  # itch.io was not even asked
            main(run)  # a plan does not need the lock
            assert len(calls) == n + 1 and len(json.load(open(out['plan']))['same']) == 2 and os.path.exists(os.path.join(packs, '.shelf-lock'))
        finally:
            g.update(saved)
    print('itch_sync.py: ok')


if __name__ == '__main__':
    main(sys.argv[1:])
