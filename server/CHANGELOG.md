# ShelfServer changelog

The team's library service (see [README.md](README.md)). Its version is its own, and is reported at `/team/whoami`.
From 0.5.0 it ships as part of the Jatify team server (imdizmo/jatify-team-server), not with Asset Shelf's releases.
Before 0.3.0 it was not released as a package. It ran only on the team's own server while it was being built.

## Not released yet (on the team's server as 0.7.7-local since 2026-12-10)

### Changed

- **Review page: judged models are hidden.** A model with a verdict no longer shows in the list; "Show again" has a
  box each for Keep, Maybe and Drop to bring them back. It replaces "only models without a verdict". The row shows on the
  packs page only.
- **Review page: before and after.** A model that has a `<name>_before` beside it in its set opens with the earlier
  version drawn over the left part, cut at a slider and turning with the main view. "Before / after" switches it off.
- **Playtest logs: a size limit that refuses.** A log that unpacks to more than 64 MB is refused with 413 (before, up
  to 200 MB was taken and the facts marked partial), and a log is read in blocks, so a small upload that unpacks to
  hundreds of megabytes no longer keeps the server busy for many seconds.
- The 421 answer to a request under a host name the server does not answer to no longer lists the names it does
  answer to. They are in the start-up log line and set with `--hosts`.
- README: a table of what observers, members, admins and the owner can each do, and the routes it had left out (review
  packs, view, verdicts, fixes and scripts, the phone pages under `/m`, the LFS routes).

### Fixed

- An I/O error while the server measures its storage (a file that vanished or cannot be read, a folder too deep to
  open) no longer ends the server. The size it could not measure is left as it was, the log says so once, and the next
  round tries again.
- An id ending in a line break is refused everywhere (maps, props, tools, projects, LFS, playtest logs, the review
  page). Before, one could make a folder with a line break in its name.
- `PUT /team/projects/{id}` refuses an id that ends in a line break or a space or is longer than 64 characters. Before,
  such an id was saved as a second copy of the project it resembled.

### Security

- Git LFS unlock needs the git-lfs or JSON content type, like lock and batch already did, so a form on another web
  page can no longer drop a visitor's lock. git-lfs itself is not affected; a hand-written client that posts unlock
  without a content type gets 415 and must add one.
- Every answer (pages, JSON, files, errors) now carries `X-Content-Type-Options: nosniff` and a
  `Content-Security-Policy` with `frame-ancestors 'none'`, so the server's pages cannot be shown inside another site's
  frame.

## [0.7.4] - 2026-12-06

### New

- **The library on a phone** at `/m/`: packs with their covers, a pack's assets with their pictures, search in both,
  and the models of unpacked packs turning in Asset Shelf's own 3D viewer (Unity's materials, the pack's saved texture
  fixes; read only). It can be installed as an app from the encrypted port.
- **An encrypted port** beside the plain one: `--tls-port`, `--tls-cert`, `--tls-key` (PEM files, from `tailscale
  cert`). The certificate is read again when its file changes.

## [0.7.3] - 2026-12-05

### New

- **Material viewer** at `/review/view` (the review page's Materials button): one model under studio, sun or overcast
  light, turning, in wireframe, and its colour, normal, roughness and alpha channels one by one. For a set made from a
  library pack (`"pack"` in its review.json), each material's colour, normal or roughness map can be swapped for any
  picture of that pack (PNG, JPEG, WebP). The owner and admins save such a fix (`/review/fixes`, kept in
  `<store>/review/fixes.json`); the viewer shows saved fixes, and Asset Shelf's `tools/review_fixes.py` writes them into
  the pack for every later import. Ships three.js 0.187.0 (MIT, `ShelfServer/review/three.LICENSE`).

## [0.7.2] - 2026-12-05

### New

- **Model review page** at `/review`: team members turn models around in 3D and leave notes, pinned to a spot or about
  the whole model, answer them and mark them done; whoever fixes the models reads the notes over `/review/notes`.
  Models are GLB files the owner puts in `<store>/review/models/<set>/`. Observers only look. Ships Google's
  model-viewer 4.4.0 (Apache-2.0, `ShelfServer/review/model-viewer.LICENSE`).
- Pack file lists (`/library/{pack}/files`) are kept on disk for a day, or until the pack changes
  (`<store>/cache/listings`): a big pack on a network share took minutes at every setup check.

## [0.7.1] - 2026-11-23

### Fixed

- A suggestion with screenshots was refused with "The server failed on this request" by the released program
  (0.7.0 as shipped in team server 0.2.0). Suggestions without pictures worked.

## [0.7.0] - 2026-11-23

### New

- **Suggestions from the team's tools.** A team member writes what to improve and adds screenshots; the tool sends
  them to `POST /team/suggestions` as one zip (`suggestion.txt` and at most 10 PNG or JPEG pictures, 20 MB at most).
  The owner and admins list them with the words shown (`GET /team/suggestions`), download one, and delete it. The
  store keeps at most 500 suggestions or 1 GB, dropping the oldest. Contract for the tools: `SUGGESTIONS.md` beside
  the team server's notes.
- Crash reports and suggestions may also say `os=web`, for a tool used in a browser.
- **Questlog's page can read the library's index and pictures**, and the maps' and props' lists and pictures, from
  the browser (for its Assets tab), and ask who the person is. Only for Questlog's page on the team machine (port
  8780), only those reads: pack files, zips and everything else stay closed to other pages. The page must be opened by the
  server's numeric address or its full name (`name.tailnet.ts.net`); a one-word name such as `nas` is not accepted.

## [0.6.1] - 2026-11-18

### Fixed

- **Started slowly, or not at all, with a large library in the Docker image.** The server watched its working folder
  for settings changes, which in the image is `/`. So before it listened, it put a watch on every folder under it,
  the library included: tens of thousands over a network mount, and close to its memory limit. It now watches only
  its own program folder.

## [0.6.0] - 2026-11-18

- **Playtest logs.** A game can send a playtest log (one gzipped `.playlog` of at most 20 MB, after the player agreed
  twice) to `POST /team/playlogs?game=…&build=…`. The server checks its header and counts its events once on arrival
  (deaths, kills, quest steps, crafts, builds, gathers, respawns, teleports; length; how it ended), so any member can
  list them with those facts and download one. The owner, admins and whoever sent a log can delete it. Who sent a log
  is kept beside it and never listed: the logs name only a random player id. The newest 2,000 (at most 2 GB) are
  kept. Each log is named by when the server received it and a hash of its bytes, so the same file sent again is kept
  once and no log can push out or stand in for another.
- **Uploads must say what they are.** A crash report needs `Content-Type: application/zip`, and a playtest log
  `application/gzip` (anything but plain text or a form). A web page open in the tailnet could otherwise post one in
  someone's name. A tool that sent a crash report without a content type gets 415 and has to add it.

## [0.5.0] - 2026-11-18

- **For a launcher's Server tab:** `GET /team/server` shows the server's version, when it started, free disk and how
  much each area holds (measured in the background). Owners and admins can add, change and remove the team's
  projects (`PUT`/`DELETE /team/projects/<id>`), without editing `projects.json` by hand.
- `--listen tailscale[:port]` finds this machine's Tailscale address by itself.
- `--projects <file>` (or `SHELF_PROJECTS_FILE`) keeps the team's project list somewhere other than beside the team
  list; a list the server may not write answers with a sentence instead of an error.
- `/healthz` answers "ok" to anyone, so a launcher or a container can tell the server is up. A line
  `SHELF_LISTENING <port>` is printed once it listens. `/team/whoami` and `/team/server` name the team server release
  it came from (`JATIFY_TEAM_SERVER`).
- **Runs on Windows too** (not tried on a real Windows machine yet). The web server is now ASP.NET Core's Kestrel
  instead of HttpListener, which on Windows needs an administrator's URL reservation. Where Tailscale's daemon socket
  isn't there (Windows, macOS), people are recognised through the `tailscale whois` command.

### Fixed

- A web page open on someone's computer in the tailnet could create or remove Git LFS file locks by posting plain
  text. Lock requests must now be JSON, as git-lfs sends them. The new admin changes need an `X-Jatify: 1` header,
  which a web page can't send. Deleting a crash report needs it too.
- The server answers only at its own names: its Tailscale address and MagicDNS names, plus any given with `--hosts`
  (or `SHELF_HOSTS`). A web page whose own domain was pointed at the server's address (DNS rebinding) could otherwise
  have passed for the server itself in the browser.
- JSON requests (project changes, LFS batch and locks) are capped while they are read, also when sent without a
  length.

## [0.4.1] - 2026-11-17, on the team's own server only

- The owner and admins can delete a crash report (`DELETE /team/crashes/<id>`).
- A crash report's file name holds a short code for the sender instead of their login. The login is kept in the
  `.json` beside it.

## [0.4.0] - 2026-11-17, on the team's own server only

- **Crash reports.** The team's tools can send a crash report (one zip, at most 20 MB) after the person who saw the
  crash clicks Send. Any team member can send one; the owner and admins list and download them at `/team/crashes`.
  The newest 500 reports (at most 1 GB) are kept.

## [0.3.0] - 2026-11-17

First release as a package: `ShelfServer-0.3.0-linux-arm64.tar.gz` (a self-contained program for an ARM64 Linux
machine on your tailnet, such as a NAS).

- **Who you are, without passwords.** People are recognised through Tailscale. Their role (owner, admin, member,
  observer) comes from the team list, `team.json`, which another team service (Questlog) writes.
- **The library, read-only,** for Asset Shelf: each pack's index, pictures and files.
- **Maps and props** that teammates publish from Groundwork and Prop Generator: each upload is a new version (the
  newest 5 are kept). Someone who publishes over a newer version is told so instead. Pictures from inside the zips
  are served too. Owners and admins can delete a version or a whole map or prop.
- **Git LFS for your projects,** with file locking, so the big files of a game repository can live on the team's own
  server. Nobody is ever asked for a password.
- **The team's projects** (`projects.json`, beside the team list), for the Jatify Launcher's project card.
- `update.sh` replaces the program and restarts it, keeping your data. `--version` prints the version.

### Not tested yet

- Clients on real Windows. The server itself was tested on an ARM64 NAS, with clients on Linux.

## [0.2.0] - 2026-11-16

Not released on its own. It added versions, pictures and delete for maps and props, `update.sh` and `--version`.

## [0.1.0] - 2026-11-16

Not released on its own. The first version: the library, maps and props, recognised by Tailscale; then Git LFS with
file locking.
