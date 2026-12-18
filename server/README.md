# ShelfServer

The team's library service. It serves an Asset Shelf library (`index/` and `packs/`) read-only, and keeps the maps and
props teammates publish (zips, kept as they are sent). It recognises callers by Tailscale and takes no passwords.

## Who may do what

- The server listens only on a Tailscale address (100.64.0.0/10), or on loopback for tests.
- For each connection it asks the local Tailscale daemon (`/localapi/v0/whois` on its unix socket) who owns the peer
  address taken from the socket. Tagged devices are not people and are refused.
- It answers only under its own names (its address, its Tailscale names, and any given with `--hosts`). A request
  under another name is refused with 421, and the answer does not say which names would do. `GET /healthz` is the
  one exception.
- Roles come from the team list, `team.json` version 1 (`{ "members": [ { "login", "name", "role" } ] }`). Another
  service on the same machine can write it; it is re-read when it changes. People Tailscale recognises but who are
  not on the list get only `/team/whoami`.

| What | observer | member | admin | owner |
|---|---|---|---|---|
| Read the library (`/library`, `/m`), the maps and props, the team's projects, the server's status | yes | yes | yes | yes |
| Send a crash report, a suggestion or a playtest log | yes | yes | yes | yes |
| List and download playtest logs, and delete one they sent | yes | yes | yes | yes |
| Delete anyone's playtest log | no | no | yes | yes |
| Git LFS: download, list locks, verify locks | yes | yes | yes | yes |
| Git LFS: push, lock, unlock their own lock | no | yes | yes | yes |
| Git LFS: unlock someone else's lock (`unlock --force`) | no | no | yes | yes |
| Publish a map or a prop | no | yes | yes | yes |
| Delete a published map or prop, or one version of it | no | no | yes | yes |
| Review: open the pages, read the models, notes, verdicts and texture fixes | yes | yes | yes | yes |
| Review: write a note, answer one, set its status, give a verdict | no | yes | yes | yes |
| Review: change a note's text, or delete a note | no | their own | yes | yes |
| Review: save a texture fix | no | no | yes | yes |
| Review: see or change anything of a private set | no | no | no | yes |
| List, download and delete crash reports and suggestions | no | no | yes | yes |
| Add, change or remove one of the team's projects | no | no | yes | yes |

### Web pages

A browser on the tailnet is recognised like any other caller, so a page from somewhere else must not be able to act
in its visitor's name:

- Every request that changes something needs what a page cannot send to another site without asking first (a
  preflight): the `X-Jatify: 1` header, a content type that is neither plain text nor a form (JSON, git-lfs's own,
  `application/zip`, `application/gzip`), or the method `PUT` or `DELETE`. The server answers a preflight only for
  `POST /team/suggestions`, and only to Questlog's page on the same machine (port 8780, under the server's numeric
  address or one of its full names). That page may also read `/team/whoami`, `/library`,
  `/library/{pack}/index/…`, `/maps`, `/props` and their pictures; nothing else.
- Every answer carries `X-Content-Type-Options: nosniff` and `Content-Security-Policy: frame-ancestors 'none'`: a
  file is never taken for a page or a script, and no other page can show the server's pages inside its own.

## The team's projects

`projects.json`, in the same folder as `team.json` unless `--projects <file>` (or `SHELF_PROJECTS_FILE`) names another
place (in a container, where the team list's folder belongs to Questlog, keep it in the server's own data), lists the
team's projects for the launcher. The owner edits it by
hand, and it is re-read when it changes:

```json
{ "version": 1, "projects": [ { "id": "game", "name": "The Game", "description": "…",
  "git": "https://example.com/owner/game.git", "lfs": "game", "setup": "tools/setup.sh",
  "branch": "main", "folder": "Game", "memoryMax": "16G" } ] }
```

`setup` is the path of a Python script (`.py`) inside the repository, never a command (a save refuses anything
else; an entry written by hand that is not `.py` is still listed, for an owner to fix): this file only chooses which of the
repository's own files runs. An entry without a valid id, git URL (`https://…` or `git@host:…`) or setup path is
dropped. An optional field that does not check out is left out.

## API (plain http, port 8781; errors are JSON `{ "error": "<a sentence for a person>", "message": the same }`)

| Request | Answer |
|---|---|
| `GET /healthz` | `ok`, to anyone: the server is up |
| `GET /team/whoami` | `{ login, name, role or null, service: "shelf", version, teamServer }` |
| `GET /team/projects` | `{ schema: 1, projects: [ { id, name, description, git, lfs (full URL or null), setup, branch?, folder?, memoryMax? } ] }` from `projects.json` beside the team list; anyone on the team |
| `POST /team/crashes?tool=…&version=…&os=…` | a crash report, one zip of at most 20 MB sent as `application/zip`, from anyone on the team (`os` is `windows`, `linux`, `macos` or `web`): `{ id }`. The newest 500 (at most 1 GB) are kept |
| `GET /team/crashes`, `GET /team/crashes/{id}`, `DELETE /team/crashes/{id}` | owner and admin: the reports, newest first (`{ id, tool, version, os, login, name, at, size }`), one report's zip, and deleting one (with `X-Jatify: 1`) |
| `POST /team/suggestions?tool=…&version=…&os=…` | a suggestion from anyone on the team: one zip of `suggestion.txt` (UTF-8, 1 to 20000 characters) and at most 10 `.png`/`.jpg` screenshots of at most 10 MB each, 20 MB in all: `{ id }`. The newest 500 (at most 1 GB) are kept |
| `GET /team/suggestions`, `GET /team/suggestions/{id}`, `DELETE /team/suggestions/{id}` | owner and admin: as for crash reports, and each row also has `text` and `screenshots` (the picture names) |
| `OPTIONS /team/suggestions` | the preflight of Questlog's page on the same machine (see Web pages): 204 |
| `GET /team/server` | anyone on the team: `{ service, version, port, started, diskFree, storage: { packs, index, lfs, maps, props, crashes, suggestions, measuredAt } }` (bytes; measured in the background) |
| `PUT /team/projects/{id}`, `DELETE /team/projects/{id}` | owner and admin, with `X-Jatify: 1` (and a JSON body for PUT): add, change or remove a project in `projects.json` |
| `POST /team/playlogs?game=…&build=…` | a playtest log (gzipped `.playlog` sent as `application/gzip`, at most 20 MB, and at most 64 MB once unpacked: 413 past either) from anyone on the team: its facts, 201 (200 when that session was already sent). 400 when it is not a playlog for that game. The newest 2,000 (at most 2 GB) are kept |
| `GET /team/playlogs[?game=…]`, `GET /team/playlogs/{id}` | anyone on the team: `[ { id, game, build, map, player, started, length, ended, counts, partial, size } ]` newest first, and one log (`partial` is always false for a log received by this version; it was true for one cut off while it was read) |
| `DELETE /team/playlogs/{id}` | owner, admin or whoever sent it, with `X-Jatify: 1` |
| `GET /library` | `[ { id, files: [ { name, size, mtime } ] } ]`: each pack's top index files |
| `GET /library/{pack}/index/{path}` | a file from `index/{pack}/` |
| `GET /library/{pack}/files` | `[ { path, size, mtime } ]`: every file of `packs/{pack}/` |
| `GET /library/{pack}/files/{path}` | a file from `packs/{pack}/` |
| `GET /maps`, `GET /props` | the newest version of each: `[ { id, name, version, size, sha256, publishedBy: { login, name }, publishedAt } ]` |
| `PUT /maps/{id}?name=…` (or `/props/…`) | the zip as the body; `If-Match: <version>` refuses (409) when someone published since. 201 new, 200 new version |
| `GET /maps/{id}/pack[?version=n]` | the zip, `ETag: "<sha256>"` (every `/maps/…` route is there for `/props/…` too) |
| `GET /maps/{id}` | `{ id, versions: [ rows as above, oldest first ] }` |
| `GET /maps/{id}/picture[?version=n]` | `picture.png` (or `thumbnail`, `preview`, `cover`; `.png` or `.jpg`) from inside the zip, at most one folder deep; 404 when there is none |
| `DELETE /maps/{id}[?version=n]` | owner and admin only: one version, or all of them |
| `GET /review`, `GET /review/packs` | the model review page: models in 3D (Google's model-viewer, embedded), notes pinned to a spot or about the whole model. `/review/packs` is the same page showing the private sets instead (the owner's own pack review) |
| `GET /review/view` | the material viewer page: one model, its texture channels, and for a set made from a library pack a picker of that pack's pictures |
| `GET /review/model-viewer.min.js`, `GET /review/three.min.js` | the scripts of those pages |
| `GET /review/models`, `GET /review/models/{set}/{name}.glb` | `[ { set, model, size, verdicts, about, private, pack } ]` from `<store>/review/models/<set>/<name>.glb` (put there by hand; nothing uploads them) and the set's `review.json` (`{ "verdicts": true, "about": "…", "private": true, "pack": "<pack id>", "sources": { "<model>": "<file in the pack>" } }`, all optional), and one model. A private set is the owner's alone |
| `GET /review/verdicts` | anyone on the team: `{ "<set>/<model>": { verdict: keep\|drop\|maybe, by, at } }` |
| `POST /review/verdicts` | members (not observers), with `X-Jatify: 1`: `{ set, model, verdict }` (`""` takes it back); answers as the GET does |
| `GET /review/fixes` | anyone on the team: `{ "<set>/<model>": { pack, source, "<material>": { base\|normal\|rough: { file, by, at } } } }` |
| `POST /review/fixes` | owner and admin, with `X-Jatify: 1`: `{ set, model, material, role: base\|normal\|rough, file }` where `file` is a picture of the set's pack (`""` takes the fix back); answers as the GET does |
| `GET /review/notes` | anyone on the team: `[ { id, set, model, text, position, normal, orbit, author, login, at, status, statusBy?, replies: [ { author, text, at } ], changed? } ]` (`position`/`normal` in metres, null for the whole model; `orbit` is the camera, `"<orbit>;<target>"`) |
| `POST /review/notes` | members (not observers), with `X-Jatify: 1`: `{ set, model, text, position?, normal?, orbit? }`, 201 with the note |
| `POST /review/notes/{id}` | with `X-Jatify: 1`: `{ status?: open\|done\|wontfix, reply?, text? }`; any member answers or sets the status, only the author, owner or an admin changes the text |
| `DELETE /review/notes/{id}` | the author, owner or an admin, with `X-Jatify: 1` |
| `GET /m`, `GET /m/view` | the library on a phone: the list of packs and assets, and the 3D viewer. Anyone on the team; `/m` only reads (another method: 405) |
| `GET /m/three.min.js`, `GET /m/manifest.webmanifest`, `GET /m/icon.png` | what those pages load, and what a phone needs to install them as an app |
| `GET /m/api/packs` | `[ { id, title, seller, assets, models, cover } ]`: every indexed pack (read once a day, in the background) |
| `GET /m/api/model/{pack}\|{path}` | the viewer's facts about one model of an unpacked pack (`.glb`, `.gltf`, `.obj` or `.fbx` under `packs/{pack}/raw/`): `{ tok, name, url, ext, pack, canFix: false, large, known, fixes }` |
| `GET /m/api/pictures/{pack}` | the paths of the pack's pictures, for the viewer to find textures by name |
| `GET /m/pack/{pack}/{path}` | a file from `packs/{pack}/`, as `/library/{pack}/files/{path}` gives it |
| `POST /lfs/{project}/objects/batch`, `GET /lfs/{project}/objects/{oid}`, `PUT /lfs/{project}/objects/{oid}` | Git LFS objects (see below) |
| `GET /lfs/{project}/locks[?path=…][&id=…]`, `POST /lfs/{project}/locks`, `POST /lfs/{project}/locks/verify`, `POST /lfs/{project}/locks/{id}/unlock` | Git LFS file locks (see below) |

Ids are 1–64 of `A–Z a–z 0–9 - _`, and nothing else (no line break at the end either). An upload is kept only once
all of it has arrived and its zip directory reads; the newest 5 versions are kept. Mtimes are Unix milliseconds. Links
and hidden files in the library are never served.

## Git LFS

Each project has an LFS endpoint at `http://<server>:8781/lfs/<project>` (the project name follows the id rule
above). A repository points at it in its `.lfsconfig`:

```ini
[lfs]
    url = http://<server>:8781/lfs/<project>
    locksverify = true
```

It serves the Batch API with the basic transfer, and File Locking (`git lfs lock`, `locks`, `unlock`). Observers
download and see locks; members and up also push and lock; an admin or owner can `unlock --force` someone else's lock.
Batch, lock and unlock requests must come as `application/vnd.git-lfs+json` (or `application/json`), as git-lfs sends
them: anything else is refused (422 for batch and lock, 415 for unlock), so a form on a web page cannot lock or unlock.
An object is stored once its size and sha256 match its oid, under `data/lfs/<project>/objects/`, and is never
changed or deleted. The server never answers 401, so git-lfs does not ask for a password (`server/test-lfs.sh` checks
this with a real git-lfs).

## Running it

```sh
server/test.sh                                  # the check: every route, on loopback
server/test-lfs.sh                              # git-lfs push, clone, lock and unlock against it
server/deploy.sh <ssh-host>:<folder>            # build for linux-arm64 (or pass a rid), copy it there, restart it
```

A release carries `ShelfServer-<version>-linux-arm64.tar.gz`. To update a running server, unpack it anywhere and run
`./update.sh <unpacked>/bin/ShelfServer` in the server's folder: it stops the server, keeps the old program as
`bin/ShelfServer.old`, and starts the new one. `data/` and `shelf.env` are kept. `GET /team/whoami` reports the
version, and the app says when the server is older than it needs.

Backups: copy `data/` and `shelf.env`. A copy can be made while the server runs. LFS objects never change once
written. Uploads land in hidden `.upload-*` files and `meta.json`/`locks.json` are replaced by a rename, so skip
dot-files. Something published during the copy can be caught with its new `meta.json` but without its zip. Stop the
server for the copy (or snapshot the volume) when that matters.

On the server, write `<folder>/shelf.env` once (`SHELF_LISTEN`, `SHELF_LIBRARY`, `SHELF_TEAM_FILE`; see `start.sh`),
then `./start.sh` and `./stop.sh`. `--listen tailscale:8781` uses this machine's own Tailscale address. Options: `--max-upload <bytes>` (4 GiB), `--tailscale-socket <path>`, `--hosts <name[:port],...>` (more names it
answers to; its address and Tailscale names are known already), `--tls-port <port> --tls-cert <pem> --tls-key <pem>` (a
second, encrypted port, read again when the certificate file changes; `tailscale cert` makes one; name its address in
`--hosts`).

**On a phone:** `/m/` lists the library's packs and assets, and turns the models of unpacked packs in the desktop app's
3D viewer (read only). Over the encrypted port, a phone's browser can install it as an app.
