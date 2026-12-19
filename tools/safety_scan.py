#!/usr/bin/env python3
"""Looks through a pack for anything that can run code once it is in a project, and writes <index>/safety.json.

    safety_scan.py <pack folder> <index folder> [<pack folder> <index folder> ...]

Levels: "danger" (runs by itself: startup Python, compiled binaries, executables, shortcuts), "review" (runs once
built or enabled: C++ sources, plugins, project modules, loose scripts; or could not be looked into: archives that
are not opened, files and folders that could not be read; or a link that opens a web page), "ok". Only names and
text files are read (.ini, .py, .uproject, .uplugin, .url); zips are listed, not unpacked, so a zip that lists an
.ini, .uproject, .uplugin or .url is "review": what such a file says is only read once it lies there unpacked. Other
archives are not opened. A text file over 1 MB is not loaded, and its size never earns it a lower level: an .ini or
.py is searched a piece at a time, a .uproject, .uplugin or .url that large is "danger". A file is judged by its
ending: what follows the last dot of its name, once the dots and spaces at the name's end are taken off (Windows
drops them, so "a.exe." runs as "a.exe"). A name that is only an ending (".exe", "..exe") is judged by it too.

safety.json is {"level", "findings", "complete"}: complete is false when a folder could not be listed, so part of
the pack was never seen. A pack folder that is not there gets no verdict at all: nothing is written, an earlier
safety.json is taken away and the exit code is 1.
"""
import contextlib, json, os, re, sys, zipfile

# .lnk, .hta, .desktop and .pif start a program when opened, the same as an .exe; so do .pyw and .wsf (a script the
# system runs on a double click), .cpl (a library), .command and .appimage (programs on macOS and Linux); a .reg
# changes the system's settings when opened. A .url is not in this list: it is read (see web_link)
EXEC = ('.exe', '.dll', '.so', '.dylib', '.bat', '.cmd', '.ps1', '.vbs', '.sh', '.jar', '.msi', '.com', '.scr', '.app',
        '.lnk', '.hta', '.desktop', '.pyw', '.wsf', '.pif', '.cpl', '.reg', '.command', '.appimage')
# .cs (Unity) and .gd (Godot) run in the engine's editor, but only once the files are inside a project and it has
# compiled or loaded them: that is "review", like C++ sources. "danger" would mark every ordinary Unity pack that
# ships scripts, and the warning would stop meaning anything.
SCRIPT = ('.py', '.pyc', '.js', '.lua', '.rb', '.pl', '.cs', '.gd')
# not opened here, so anything could be inside; .tar.gz and the like end in the last four
ARCHIVE = ('.7z', '.rar', '.unitypackage', '.tar', '.tgz', '.tbz', '.tbz2', '.txz', '.tzst', '.gz', '.bz2', '.xz', '.zst')
# any array-op prefix Unreal accepts (+ - . !), a byte-order mark, spaces
STARTUP_INI = re.compile(r'^\ufeff?\s*[^A-Za-z0-9\s]*\s*(StartupScripts|ExecCmds)\s*=', re.I | re.M)
DANGEROUS_PY = re.compile(r'\b(subprocess|os\.system|os\.popen|urllib|requests|socket|ctypes|eval\(|exec\(|base64)\b')
STARTUP_WORDS = re.compile('startupscripts|execcmds', re.I)
# read where they lie loose; inside a zip only their names are seen
CONFIG = ('.ini', '.uplugin', '.uproject', '.url')
# what a line of a .url file points at: another computer's share, or an address with its kind in front ("file:",
# "javascript:"; one letter is a drive, "C:")
SHARE = re.compile(r'\\\\|//')
KIND = re.compile(r'([a-z][a-z0-9+.-]+):', re.I)
BIG = 1 << 20  # a text file up to this size is loaded and read as a whole


def base(name):
    """A file's own name as Windows would take it, in lower case: without the folders before it (a path inside a zip
    may be written with either slash) and without the dots and spaces at its end, which Windows drops."""
    return name.lower().replace('\\', '/').rsplit('/', 1)[-1].rstrip(' .')


def ending(name):
    """The lower-case ending a file is judged by: everything from the last dot of its name. '.exe' for 'Setup.EXE',
    for a path inside a zip, for 'a.exe.' and 'a.exe ', and for names that are nothing but an ending ('.exe',
    '..exe'), which os.path.splitext takes for names with no ending at all."""
    low = base(name)
    return low[low.rfind('.'):] if '.' in low else ''


def web_link(data):
    """Whether a .url file (an internet shortcut, text like an .ini) does nothing but open a web page: it names an
    address, every address it names is http or https, and no other line (the icon, the folder to start in) points
    at another computer's share or at an address of another kind. Windows fetches the icon when the folder is merely
    shown, and "file:" or a script address starts what it names. Every way the text can be read counts."""
    pages = 0
    for text in ini_texts(data)[0]:
        for line in text.split('\n'):
            key, eq, value = (x.strip() for x in line.partition('='))
            if not eq:
                continue
            if key.lower() == 'url':
                if not re.match(r'https?://', value, re.I):
                    return False
                pages += 1
            elif SHARE.match(value) or (KIND.match(value) and KIND.match(value).group(1).lower() not in ('http', 'https')):
                return False
    return pages > 0


def found_in_big(p, rx):
    """What rx finds in a file too large to load, read a piece at a time: padding a file must not be a way to a
    lower level. NUL bytes are dropped, so plain words are found in UTF-16 and UTF-32 text as well."""
    hits, tail = set(), ''
    with open(p, 'rb') as f:
        for piece in iter(lambda: f.read(BIG), b''):
            text = tail + piece.replace(b'\x00', b'').decode('latin-1')
            # a match at the very start of the carried-over end was already judged last time, with what stood before it
            hits.update(m.group(0) for m in rx.finditer(text) if m.start() or not tail)
            tail = text[-64:]  # longer than anything rx looks for: a match across two pieces is still found
    return sorted(hits)


def ini_texts(b):
    """Every way Unreal could read an .ini: by its byte-order mark (UTF-32/UTF-16/UTF-8), else UTF-8, plus lenient
    UTF-8 and UTF-16 (both orders) with NULs dropped. Returns (texts, clean): clean is False when the strict decode
    failed or left NUL bytes. Line endings are normalised so a bare CR ends a line, as it does for Unreal."""
    strict = None
    for bom, enc in ((b'\xff\xfe\x00\x00', 'utf-32-le'), (b'\x00\x00\xfe\xff', 'utf-32-be'), (b'\xff\xfe', 'utf-16-le'),
                     (b'\xfe\xff', 'utf-16-be'), (b'\xef\xbb\xbf', 'utf-8')):
        if b.startswith(bom):
            body, codec = b[len(bom):], enc
            break
    else:
        body, codec = b, 'utf-8'
    try:
        strict = body.decode(codec)
    except UnicodeDecodeError:
        pass
    clean = strict is not None and '\x00' not in strict
    texts = [strict] if strict is not None else []
    texts += [b.decode(c, errors='replace') for c in ('utf-8', 'utf-16-le', 'utf-16-be')]
    return [t.replace('\x00', '').replace('\r\n', '\n').replace('\r', '\n') for t in texts], clean


def descriptor(data):
    """(code modules, build-step commands) a .uplugin/.uproject declares; raises on anything not the expected shape.
    Takes the file's bytes: json finds UTF-8, UTF-16 and UTF-32 by itself, with or without a byte-order mark."""
    pairs = json.loads(data, object_pairs_hook=list)
    if not isinstance(pairs, list) or any(not isinstance(p, tuple) for p in pairs):
        raise ValueError('not a JSON object')
    keys = [k.lower() for k, _ in pairs]
    if len(keys) != len(set(keys)):
        raise DuplicateKeys(', '.join(sorted({k for k in keys if keys.count(k) > 1})))
    # Unreal's JSON reader is not case-sensitive about these keys: compare in lower case
    obj = {k.lower(): (dict(v) if isinstance(v, list) and all(isinstance(x, tuple) for x in v) else v) for k, v in pairs}
    mods = obj.get('modules') or []
    if not isinstance(mods, list):
        raise ValueError('Modules is not a list')
    steps = []
    for k in ('prebuildsteps', 'postbuildsteps'):  # shell commands Unreal runs when it builds the project or plugin
        v = obj.get(k)
        if isinstance(v, dict):
            steps += [str(c) for cmds in v.values() for c in (cmds if isinstance(cmds, list) else [cmds])]
        elif v:
            steps.append(str(v))
    return [dict(m).get('Name', '?') if isinstance(m, (dict, list)) else '?' for m in mods], steps


class DuplicateKeys(ValueError):
    pass


def scan(pack):
    if not os.path.isdir(pack):  # a pack that is not there (a mount that dropped) is not a clean pack
        raise NotADirectoryError(f'no such pack folder: {pack}')
    findings, unread = [], []

    def add(level, rule, path, detail=''):
        findings.append({'level': level, 'rule': rule, 'path': os.path.relpath(path, pack), 'detail': detail})

    def inspect(p, f):
        low = base(f)
        ext = ending(f)
        if ext in EXEC:
            add('danger', 'Executable or library', p)
        elif ext == '.url':
            # a link to the publisher's page is a common extra and no program: it is listed, so that it is seen, but
            # it does not keep a pack out of a project. A shortcut to anything else (a file, a program, another
            # computer's share) is rated like a program
            with open(p, 'rb') as fh:
                data = fh.read(BIG + 1)
            if len(data) <= BIG and web_link(data):
                add('review', 'Link to a web page: opens the browser when opened', p)
            else:
                add('danger', 'Shortcut that opens a file or a program, not a web page', p)
        elif low == 'init_unreal.py':
            add('danger', 'init_unreal.py: Unreal runs it every time the editor starts', p)
        elif ext in SCRIPT:
            level, detail = 'review', ''
            if ext == '.py':
                if os.path.getsize(p) <= BIG:
                    hits = sorted(set(DANGEROUS_PY.findall(open(p, errors='replace').read())))
                else:
                    hits = found_in_big(p, DANGEROUS_PY)
                if hits:
                    level, detail = 'danger', 'uses ' + ', '.join(hits)
            add(level, 'Script', p, detail)
        elif ext == '.ini':
            if os.path.getsize(p) > BIG:
                if found_in_big(p, STARTUP_WORDS):
                    add('danger', 'Config runs commands or Python when the editor starts (StartupScripts/ExecCmds)', p)
                else:
                    add('review', 'Config file too large to inspect', p)
            else:
                # every reading counts and the worst one wins: a decode problem never lowers the level
                texts, clean = ini_texts(open(p, 'rb').read())
                low = [t.lower() for t in texts]
                if any(STARTUP_INI.search(t) for t in texts) or any('startupscripts' in t or 'execcmds' in t for t in low):
                    add('danger', 'Config runs commands or Python when the editor starts (StartupScripts/ExecCmds)', p)
                elif any('pythonscriptplugin' in t for t in low):
                    add('review', 'Config mentions Python start-up settings', p)
                if not clean:
                    add('review', 'Config file that does not read as clean text (encoding or NUL bytes)', p)
        elif ext in ('.uplugin', '.uproject'):
            if os.path.getsize(p) > BIG:
                # not loaded, and searching it for words is not enough (JSON can spell a key with \u escapes); no real
                # descriptor is near this size, and only "danger" keeps the editor and a pull away from it
                add('danger', 'Descriptor too large to inspect: it could hold build steps', p)
                return
            with open(p, 'rb') as fh:
                data = fh.read()
            try:
                mods, steps = descriptor(data)
            except DuplicateKeys as e:
                add('danger', 'Descriptor repeats keys that differ only in case (one reader may see another value)', p, str(e))
                return
            except ValueError as e:
                # it does not parse here, but Unreal's reader may be more forgiving: go by the words, in every reading
                if any('buildsteps' in t.lower() for t in ini_texts(data)[0]):
                    add('danger', 'Descriptor that does not parse and mentions build steps', p, f'{type(e).__name__}: {e}'[:200])
                    return
                raise
            if mods:
                add('review', ('Plugin' if ext == '.uplugin' else 'Project') + ' with code modules', p, ', '.join(mods))
            if steps:
                add('danger', 'Build steps: shell commands Unreal runs when building', p, ' | '.join(steps)[:300])
        elif ext == '.zip':
            with zipfile.ZipFile(p) as z:
                names = z.namelist()
            bad = [n for n in names if ending(n) in EXEC or n.lower().rstrip(' .').endswith('init_unreal.py')]
            if bad:
                add('danger', 'Archive holds executables or startup scripts', p, ', '.join(bad[:5]))
            elif any(ending(n) in SCRIPT for n in names):
                add('review', 'Archive holds scripts', p)
            # loose, these are read for start-up commands, build steps and what a link opens; in here only their
            # names are seen, and a name alone must not pass as clean
            unseen = [n for n in names if ending(n) in CONFIG]
            if unseen:
                add('review', 'Archive holds config, project or link files (not read): they could run commands once unpacked', p, ', '.join(unseen[:5]))
            inner = [n for n in names if ending(n) in ARCHIVE + ('.zip',)]
            if inner:
                add('review', 'Archive inside an archive (not opened): could hide content', p, ', '.join(inner[:5]))
        elif ext in ARCHIVE:
            add('review', 'Archive that is not opened: could hide content', p)

    def unreadable(e):
        # os.walk would skip the folder without a word: a network error in mid-scan must not end as "ok"
        unread.append(e.filename)
        add('review', 'Folder that could not be read (not inspected)', e.filename or pack, f'{type(e).__name__}: {e.strerror}'[:200])

    for d, dirs, files in os.walk(pack, onerror=unreadable):
        rel = os.path.relpath(d, pack).replace('\\', '/')
        if rel.endswith('/Source') or rel == 'unreal/Source':
            add('review', 'C++ source code: compiled into the project when it is built', d)
        if rel.endswith('/Binaries'):
            add('danger', 'Compiled binaries: native code that loads with the plugin or project', d)
        for name in dirs:
            if os.path.islink(os.path.join(d, name)):
                add('review', 'Symbolic link (not followed)', os.path.join(d, name))
        for f in files:
            p = os.path.join(d, f)
            if os.path.islink(p) or not os.path.isfile(p):
                add('review', 'Symbolic link or special file (not inspected)', p)
                continue
            try:
                inspect(p, f)
            except Exception as e:  # fail closed: what cannot be read is listed for review, never passed as clean
                add('review', 'Could not inspect', p, f'{type(e).__name__}: {e}'[:200])
    level = 'danger' if any(f['level'] == 'danger' for f in findings) else 'review' if findings else 'ok'
    return {'level': level, 'findings': findings, 'complete': not unread}


def main():
    args = sys.argv[1:]
    if args == ['--self-check']:
        return _check()
    if len(args) < 2 or len(args) % 2:
        sys.exit(__doc__)
    sys.exit(1 if scan_all(zip(args[::2], args[1::2])) else 0)


def scan_all(pairs):
    """Scans each (pack folder, index folder); returns how many could not be scanned at all."""
    failed = 0
    for pack, index in pairs:
        try:
            r = scan(pack)
        except OSError as e:
            # no verdict, and the one from an earlier scan must not stay as if it were current
            with contextlib.suppress(OSError):
                os.remove(os.path.join(index, 'safety.json'))
            print(f"{os.path.basename(pack.rstrip('/'))}: NOT SCANNED, {type(e).__name__}: {e}")
            failed += 1
            continue
        os.makedirs(index, exist_ok=True)
        with open(os.path.join(index, 'safety.json.part'), 'w') as f:
            json.dump(r, f, indent=1)
        os.replace(os.path.join(index, 'safety.json.part'), os.path.join(index, 'safety.json'))
        print(f"{os.path.basename(pack.rstrip('/'))}: {r['level']}, {len(r['findings'])} findings")
        for x in r['findings'][:8]:
            print(f"  [{x['level']}] {x['rule']}: {x['path']} {x['detail']}")
    return failed


def _check():
    import io, tempfile
    with tempfile.TemporaryDirectory() as d:
        def pack(name, files):
            """A made-up pack: {relative path: bytes or text}."""
            for rel, body in files.items():
                p = os.path.join(d, name, rel)
                os.makedirs(os.path.dirname(p), exist_ok=True)
                with open(p, 'wb') as f:
                    f.write(body if isinstance(body, bytes) else body.encode())
            return os.path.join(d, name)

        def level(files):
            r = scan(pack('one', files))
            for rel in files:
                os.remove(os.path.join(d, 'one', rel))
            return r['level'], r['findings']

        def zipped(names):
            b = io.BytesIO()
            with zipfile.ZipFile(b, 'w') as z:
                for n in names:
                    z.writestr(n, 'x')
            return b.getvalue()

        clean = pack('clean', {'raw/a.png': 'x', 'raw/readme.txt': 'x', 'raw/models.zip': zipped(['a.fbx'])})
        assert scan(clean) == {'level': 'ok', 'findings': [], 'complete': True}

        # what was caught before still is
        assert level({'unreal/Content/Python/init_unreal.py': ''})[0] == 'danger'
        assert level({'unreal/Config/DefaultEngine.ini': '[x]\n+ExecCmds=py a.py\n'.encode('utf-16')})[0] == 'danger'

        # a pack folder that is not there: no verdict, the old one goes, nothing is made in the index
        try:
            scan(os.path.join(d, 'absent'))
            raise AssertionError('a missing pack folder must not be scanned as clean')
        except NotADirectoryError:
            pass
        old = pack('index-of-absent', {'safety.json': '{"level": "ok", "findings": []}'})
        with contextlib.redirect_stdout(io.StringIO()):
            assert scan_all([(os.path.join(d, 'absent'), old), (os.path.join(d, 'absent'), os.path.join(d, 'never-made'))]) == 2
            assert scan_all([(clean, os.path.join(d, 'index-of-clean'))]) == 0
        assert not os.path.exists(os.path.join(old, 'safety.json')) and not os.path.exists(os.path.join(d, 'never-made'))
        with open(os.path.join(d, 'index-of-clean', 'safety.json')) as f:
            assert json.load(f)['level'] == 'ok'

        # a folder that cannot be listed (a network error in mid-scan): os.walk reports it, the scan is not "ok"
        half = pack('half', {'raw/seen/a.png': 'x', 'raw/lost/init_unreal.py': ''})
        real = os.scandir

        def failing(path):
            if os.path.basename(os.fspath(path)) == 'lost':
                raise OSError(5, 'Input/output error', os.fspath(path))
            return real(path)
        os.scandir = failing
        try:
            r = scan(half)
        finally:
            os.scandir = real
        assert r['level'] == 'review' and r['complete'] is False, r
        assert [x['path'] for x in r['findings']] == [os.path.join('raw', 'lost')], r
        assert scan(half)['level'] == 'danger'  # and with the folder readable it is seen

        # archives that are not opened, and a zip inside a zip
        for name in ('a.7z', 'a.rar', 'a.unitypackage', 'a.tar', 'a.tar.gz', 'a.tgz', 'a.tar.bz2', 'a.tar.xz', 'A.RAR'):
            lv, fs = level({'raw/' + name: 'x'})
            assert lv == 'review' and 'could hide content' in fs[0]['rule'], (name, fs)
        lv, fs = level({'raw/outer.zip': zipped(['models/a.fbx', 'more/inner.zip'])})
        assert lv == 'review' and fs[0]['detail'] == 'more/inner.zip', fs
        assert level({'raw/outer.zip': zipped(['inner.7z'])})[0] == 'review'
        assert level({'raw/outer.zip': zipped(['run.lnk'])})[0] == 'danger'
        for name in ('Proj/Content/Python/Init_Unreal.py', 'Proj\\Content\\Python\\init_unreal.py', 'Python/init_unreal.py.'):
            assert level({'raw/outer.zip': zipped([name])})[0] == 'danger', name
        assert level({'raw/broken.zip': 'not a zip'})[0] == 'review'

        # files that start a program when opened; engine scripts only ask for a look
        for name in ('a.lnk', 'a.hta', 'a.desktop', 'A.LNK', 'tool.pyw', 'run.wsf', 'a.pif', 'a.cpl', 'a.reg',
                     'a.command', 'a.AppImage'):
            assert level({'raw/' + name: 'x'})[0] == 'danger', name
        # a name that is nothing but an ending, with one dot or more, and one with dots or spaces after its ending
        # (Windows drops those) are judged like any other file with that ending, loose and inside a zip, whichever
        # slash the zip writes its folders with
        for name in ('.exe', '.bat', '.sh', '.lnk', '.desktop', '.EXE', '..exe', '...bat', '..lnk', '..dll', 'a.exe.',
                     'a.bat ', 'a.exe. .'):
            assert level({'raw/' + name: 'x'})[0] == 'danger', name
            assert level({'raw/a.zip': zipped(['bin/' + name])})[0] == 'danger', name
            assert level({'raw/a.zip': zipped(['bin\\' + name])})[0] == 'danger', name
        for name in ('.py', '.7z', '.zip', '..py', '..7z', '..zip', 'a.py.'):  # the zips are none: not inspected
            assert level({'raw/' + name: 'x'})[0] == 'review', name
            assert level({'raw/a.zip': zipped(['bin/' + name])})[0] == 'review', name
            assert level({'raw/a.zip': zipped(['bin\\' + name])})[0] == 'review', name
        for name in ('.ini', '..ini', 'a.ini.'):
            assert level({'raw/' + name: '[x]\n+ExecCmds=py a.py\n'})[0] == 'danger', name
        for name in ('..uplugin', 'P.uproject.'):
            assert level({'raw/' + name: json.dumps({'PreBuildSteps': {'Win64': ['calc.exe']}})})[0] == 'danger', name
            assert level({'raw/a.zip': zipped(['Proj\\' + name])})[0] == 'review', name
        assert level({'unreal/Content/Python/init_unreal.py.': ''})[0] == 'danger'
        # Windows cannot hold a file named '...'
        assert level({'raw/.gitignore': 'x', 'raw/.hidden': 'x', 'raw/notes.': 'x', **({} if os.name == 'nt' else {'raw/...': 'x'})}) == ('ok', [])
        assert [ending(n) for n in ('Setup.EXE', 'a/b/.Sh', 'a\\b\\run.BAT', 'a.b/readme', 'a.tar.gz', '..exe', 'a.exe. ', 'a\\.exe', '. .')] \
            == ['.exe', '.sh', '.bat', '', '.gz', '.exe', '.exe', '.exe', '']

        # a .url is read: a link to a web page is listed for a look, anything else a shortcut can open is "danger"
        link = '[InternetShortcut]\r\nURL=https://example.com/packs\r\nIconIndex=0\r\nIconFile=C:\\Windows\\System32\\url.dll\r\n'
        for body in (link, link.encode('utf-16'), b'\xef\xbb\xbf' + link.encode(), '[InternetShortcut]\nurl = HTTP://example.com\n'):
            lv, fs = level({'raw/Visit Site.url': body})
            assert lv == 'review' and fs[0]['rule'].startswith('Link to a web page'), (body, fs)
        for body in ('x', '', '[InternetShortcut]\nURL=file:///C:/Windows/System32/calc.exe\n', '[InternetShortcut]\nURL=\\\\host\\share\\run.exe\n',
                     '[InternetShortcut]\nURL=javascript:alert(1)\n', '[InternetShortcut]\nURL=C:\\tools\\run.exe\n',
                     link + 'URL=file://host/share/run.hta\n', link + 'IconFile=\\\\host\\share\\icon.ico\n',
                     link + 'IconFile=//host/share/icon.ico\n', link + 'WorkingDirectory=file://host/share\n',
                     (link + 'URL=file://host/run.hta\n').encode('utf-16'), link + ' ' * BIG):
            lv, fs = level({'raw/Visit Site.URL': body})
            assert lv == 'danger' and fs[0]['rule'].startswith('Shortcut'), (body[:80], fs)
        lv, fs = level({'raw/a.zip': zipped(['docs/Visit Site.url'])})  # not read in there: its name is no clean verdict
        assert lv == 'review' and 'not read' in fs[0]['rule'], fs
        # a config or project file inside a zip is not read there: its name alone is not a clean verdict
        for name in ('Proj/Config/DefaultEngine.ini', 'Plugins/P/P.uplugin', 'Proj/P.UPROJECT'):
            lv, fs = level({'raw/kit.zip': zipped(['model.fbx', name])})
            assert lv == 'review' and 'not read' in fs[0]['rule'] and fs[0]['detail'] == name, (name, fs)
        for name in ('Assets/Editor/Tool.cs', 'addons/tool.gd'):
            lv, fs = level({'raw/' + name: 'x'})
            assert lv == 'review' and fs[0]['rule'] == 'Script', (name, fs)

        # a descriptor in UTF-16 (or UTF-8 with a byte-order mark) is read like any other
        steps = json.dumps({'FileVersion': 3, 'PreBuildSteps': {'Win64': ['calc.exe']}})
        for enc in ('utf-8', 'utf-8-sig', 'utf-16', 'utf-16-le', 'utf-16-be', 'utf-32'):
            lv, fs = level({'unreal/Plugins/P/P.uplugin': steps.encode(enc)})
            assert lv == 'danger' and fs[0]['rule'].startswith('Build steps') and 'calc.exe' in fs[0]['detail'], (enc, fs)
        lv, fs = level({'unreal/Plugins/P/P.uplugin': json.dumps({'Modules': [{'Name': 'M'}]}).encode('utf-16')})
        assert lv == 'review' and fs[0]['detail'] == 'M', fs
        assert level({'unreal/Plugins/P/P.uplugin': json.dumps({'FileVersion': 3}).encode('utf-16')}) == ('ok', [])
        # one that does not parse is "danger" when it speaks of build steps, "review" otherwise: never "ok"
        assert level({'unreal/Plugins/P/P.uplugin': (steps[:-1] + ',}').encode('utf-16')})[0] == 'danger'
        lv, fs = level({'unreal/Plugins/P/P.uplugin': '{"FileVersion": 3,}'})
        assert lv == 'review' and fs[0]['rule'] == 'Could not inspect', fs

        # padding a file past the size that is loaded is not a way to a lower level
        pad = ' ' * BIG
        for name in ('unreal/Plugins/P/P.uplugin', 'unreal/P.uproject'):
            assert level({name: steps[:-1] + pad + '}'})[0] == 'danger', name
            assert level({name: '{"FileVersion": 3' + pad + '}'})[0] == 'danger', name
        for enc in ('utf-8', 'utf-16'):
            assert level({'unreal/Config/DefaultEngine.ini': ('[x]\n' + pad + '\n+ExecCmds=py a.py\n').encode(enc)})[0] == 'danger', enc
        assert level({'unreal/Config/DefaultEngine.ini': '[x]\n' + pad})[0] == 'review'
        lv, fs = level({'raw/tool.py': '#' + pad + '\nimport subprocess\n'})
        assert lv == 'danger' and fs[0]['detail'] == 'uses subprocess', fs
        assert level({'raw/tool.py': '#' + pad + '\nmysubprocesses = 1\n'})[0] == 'review'
        # a word that lies across two pieces is found; the end of a longer word, carried over to the next piece
        # (the last 64 characters are), is not taken for a word of its own
        assert level({'raw/tool.py': '#' * (BIG - 12) + '\nimport subprocess\n'})[1][0]['detail'] == 'uses subprocess'
        assert level({'raw/tool.py': '#' * (BIG - 65) + 'xsubprocess' + ' ' * 54 + '\n' * 10})[0] == 'review'
    print('safety_scan.py: ok')


if __name__ == '__main__':
    main()
