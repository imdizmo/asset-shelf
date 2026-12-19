# Asset Shelf

A desktop browser for your library of 3D asset packs: every asset of every pack in one grid with its picture, filters by
kind, tag, pack and licence, and buttons to send what you picked to **Unreal**, **Blender**, **Unity** or **Godot**,
with everything it needs.

It reads Unreal packs (from Fab or the old Unreal Marketplace) and loose files (FBX, glTF, OBJ, `.blend`, Unity
packages, from itch.io or anywhere). Unreal packs are indexed **without Unreal**: the asset list, details,
dependencies and the Content Browser's own pictures are read straight from the `.uasset` files.

Status: used daily on Linux; the current version is at the top of [CHANGELOG.md](CHANGELOG.md). The Windows package
is built with every release, and the checks set up for every push build the app and the command line on Windows and
run the Python tools' own checks there, but nobody has used it on Windows by hand yet. There is no macOS package.

## What it does

- **One grid for everything.** Kinds as tabs (meshes, characters, animations, effects, sounds, blueprints, maps,
  materials, textures), tags, packs and licences as filters, search, collections, favourites, notes and saved filters.
- **What comes with an asset.** Each asset lists the packages it needs (followed through the pack) and what works with
  it (animations on the same skeleton, blueprints that use it). Duplicates shipped in several packs are linked.
- **Packs view.** Every pack with its store pictures, description and licence, and a preview of its assets. A pack's
  page says whether it was checked for code and has **Check this pack** (the safety scan for that one pack) and, for
  packs the Fab sync downloaded, **Verify files** (every file against the list it was downloaded from; there is no
  repair yet).
- **Send to Unreal.** Copies the asset and everything it needs into the project's `Content` at the same paths, after a
  preview of what will be copied. Never overwrites. Flags packs saved with a newer Unreal than the project, packs with
  C++ code or plugins, and anything that could run code (the safety scan).
- **Send to / Open in Blender.** Imports into the open Blender (through the add-on) or a new Blender window, with the
  materials wired: base colour, normal (DirectX for Unreal assets), roughness, metallic, packed ORM maps, emission.
  A job that fails is kept in the outbox's `failed/` folder with `<job>.error.txt` beside it; moving the .json back
  into the outbox tries it again.
- **Send to Unity.** The model, the textures its materials use, and Unity materials for the project's pipeline (URP,
  HDRP or Built-in), with the import settings written so normal maps and data maps come in right. A send arrives
  whole or leaves nothing in the project, and two textures with the same file name are both kept.
- **Send to Groundwork.** Meshes become self-contained .glb files (textures embedded, capped at 2048 px; origin at the
  base, metres, Y up) delivered to Groundwork's inbox (`~/.local/share/Groundwork/inbox`, `%LOCALAPPDATA%\Groundwork\inbox`
  on Windows); the open map takes them in, and the status bar shows Groundwork's answer.
- **Send to Godot.** Meshes become self-contained .glb files (the same conversion as Groundwork's) at
  `assets/asset_shelf/<pack>/<asset>.glb` in the Godot project picked with File > Godot project…; Godot imports them
  when its editor next gets the focus. Never overwrites, never writes outside the project, and adds the provenance
  line.
- **Sounds by what they sound like.** Measured from the audio (no AI): length, loudness, pitch, brightness, attack,
  clean loops, channels. Filter and order the Sounds tab by them and play a sound from its details.
- **Prepare a model (with Blender).** Check it for holes, inside-out faces and stray specks; repair, lighten, add
  LODs and a collision shape; export for Unreal, Godot, Groundwork or Blender, with a report. The asset is never
  changed.
- **Live 3D view.** A model of an unpacked pack (glTF/GLB, OBJ, FBX) turns in the details pane as soon as it is
  picked, read by the page itself (no Blender): studio, sun or overcast light, wireframe, colour, normal, roughness and
  alpha views one at a time, animation clips, a large window (⤢). Its textures are matched by name across the pack;
  under **Materials**, *Choose…* puts any of the pack's pictures on a material, and the choice is saved into the pack
  (`materials.fix.json`), which every Blender step then follows. An Unreal asset is shown the same way after an export
  (**Show in 3D**, about 20 s). Uses the system's web view (WebView2 on Windows, WebKitGTK 4.1 on Linux); without
  one, **Spin in 3D** renders a turntable with headless Blender.
- **Free sources.** Poly Haven (models and textures; powered by Poly Haven) and ambientCG (materials), all CC0: pick
  from their catalogs, and the assets come in with their provenance filled in. Kenney's packs come through itch.io:
  claim the free ones on kenney.itch.io, and the itch.io sync brings them in.
- **Browse free assets.** File > Browse free assets… shows what the free sources offer as tiles with pictures:
  publishers and packs from the [Free Game Dev Assets](https://github.com/TMHSDigital/Free-Game-Dev-Assets) catalog
  (its data is CC0; every licence read at its source and dated), all of Poly Haven and ambientCG, Quaternius's packs,
  and a live search of Sketchfab (downloadable CC0 and CC Attribution models). Each entry has
  its description, licence, whether credit is needed, and a button to its page; Poly Haven and ambientCG entries, and
  free packs whose page is on itch.io, can be added to the library there. With a team or shared library, members browse and the owner adds.
- **Library sync.** Fab (sign in with your Epic account) and itch.io (an API key): what is new or updated, downloaded
  and checked file by file, then indexed. A preview first; nothing is downloaded until you say so. An update is
  swapped in only when the new copy is complete, so a download that fails leaves the pack as it was; a pack whose
  files were replaced shows as not checked for code until the new files are scanned. A running sync,
  index run or free-assets download can be stopped from the status line (Stop) and goes on from there when started
  again; at the end the status tells what was downloaded and indexed and what failed, with the failed packs and
  their reasons in a small window.
- **Add your own models.** File > Add a folder or archive…, or a folder or a .zip/.7z/.rar dropped onto the window,
  becomes a pack of its own: copied in (the original kept, links left out, no pack written over), then indexed.
  File > Add what is in the inbox folder does the same for everything placed in the library's `inbox/` folder.
- **Remove a pack for good.** A pack's page in the Packs view has **Remove from the library…**: its files and index
  are deleted and the pack goes on the library's removed list, so no sync downloads it again although the source
  still has it. File > Removed packs… shows the list and lets a pack back in; a free pack you add again by hand
  comes off the list by itself; a pack whose removal left files on disk is marked there and has **Delete again**.
- **One writer at a time.** The app and the tools hold the library (a `.shelf-lock` file in the packs folder) while
  they download into it, index it, add to it or remove from it; a second job says who holds the library and waits for
  you to start it again. A job that is running never loses the library, however long it runs; a lock left by a crash
  is taken over by the next job. A sync asks before downloading into an empty packs folder, in case a network share
  is not mounted.
- **Debug log** (View > Debug log, Ctrl+Shift+L): every step with its timing.

## Download

Releases have packages for Linux (x64: an `.AppImage`, or a `.tar.gz`) and Windows (x64, `.zip`). The AppImage is one
file: make it executable and run it (an AppImage launcher such as Gear Lever adds it to the app menu). The archives
unpack anywhere; run `AssetShelf` (`AssetShelf.exe`), and on Linux `./install-desktop-entry.sh` adds it to the app menu
with its icon (run it again after moving the folder; `--remove` takes it out). .NET and Python are included. Blender, Python and
Unreal are found on the `PATH` or set in `settings.json` (`Blender`). Windows builds are made by the same CI but not yet tested on Windows; reports are welcome.

From the release after 0.7.0 on, each release also has a `SHA256SUMS` file: put it beside what you downloaded and run
`sha256sum -c --ignore-missing SHA256SUMS` (on Windows, `Get-FileHash <file> -Algorithm SHA256` in PowerShell and
compare with that file's line).

To make a release: push a tag such as `v0.2.0` (`.github/workflows/release.yml` builds the packages with
`scripts/package.sh` and publishes them).

## Requirements

| For | Needs |
|---|---|
| The app | nothing for a release package; the .NET 10 SDK to build from source |
| Indexing Unreal packs | nothing more (ShelfIndex, .NET) |
| Exporting Unreal meshes, characters and animations to Blender/Unity/Groundwork | nothing more: meshes, skinned characters with their skeleton, animations (UE 4 and UE 5, including 5.2+ sequencer data) and textures wired as each material uses them are read straight from the packages (ShelfIndex) |
| Exporting other Unreal assets (effects, blueprints, maps) | Unreal Engine 5.8 or later. On Windows the app offers to install it through Epic's launcher (installing the launcher too) when none is found; elsewhere put it in `~/UnrealEngine` or set `UnrealEngine` in the settings |
| Loose files, materials, turntables, Unity prep | Blender 5.1 or later on the `PATH` |
| Fab and itch.io sync | `secret-tool` (libsecret) on Linux, for keeping the sign-in in the system keyring (without it, and on Windows, the sign-in is kept in a plain file: see Notes); the first sync offers to set up its packages (legendary-gl, requests) in `~/.local/share/asset-shelf/venv` |
| Unity | a Unity project (tested with Unity 6; glTF models are not handled yet) |
| Godot | a Godot 4 project (the folder holding `project.godot`; the import was tried headless with Godot 4.6) and Blender for the .glb conversion |

## Setup

```sh
git submodule update --init   # third_party/CUE4Parse
dotnet build app -c Release
dotnet build tools/ShelfIndex -c Release
python3 -m venv tools/.venv && tools/.venv/bin/pip install -r tools/requirements.txt
```

The Blender add-on is `blender/asset_shelf_bridge.py` (Edit > Preferences > Add-ons > Install from Disk). Once a
`.blend` from the library was imported, Auto Run Python Scripts is off for the rest of that Blender session
(Preferences > Save & Load turns it back on). A model cannot read files outside its own pack: a `.gltf`, `.glb` or
`.obj` that names a buffer, picture or material file outside the pack's `raw` folder (outside its own folder, for a
model that is not in a pack) is refused, and a picture that an OBJ's material file or an FBX names outside is looked
for inside the pack instead. The Unreal plugin in `unreal/AssetShelf` is only needed for the older Unreal-based indexing path
(`index_library.py --unreal`) and for rendered pictures of effects. That path does not open a pack the safety scan
rates "danger" or could not scan completely, and never links a pack's Python folder.

Settings live in `~/.config/asset-shelf/settings.json` (most are also in the File menu):

```json
{
  "Packs": "/path/to/library/packs",
  "Index": "/path/to/library/index",
  "UnrealProject": "",
  "UnityProject": "",
  "UnityFolder": "Assets/AssetShelf",
  "UnityMirrorPack": false,
  "GodotProject": ""
}
```

Run with `dotnet run --project app -c Release` (add `--debug` to open the log on start).

### Sharing a library with a team

Put the library folder (holding `packs/` and `index/`) on a file server (SMB, such as a NAS) and give each team member
an account there with read-only access to it. Each member uses File > Connect to a shared library… with
`\\server\share\folder`, a user name and a password. The password is kept by the system (Windows Credential
Manager; on Linux the keyring, and the share is mounted with GNOME's gvfs-smb). A library the user cannot write to
opens in member mode: Sync and sign-in are hidden, so only the owner syncs and indexes it. The connection is kept as
`Share` and `ShareUser` in the settings.

### A team library server

On a team whose machines share a [Tailscale](https://tailscale.com) network, the library can be served by
`server/ShelfServer` instead (see [server/README.md](server/README.md)). Nobody signs in: the server asks Tailscale
who is connecting and finds them in the team list. Asset Shelf uses the server given by File > Team server…, or by
`JATIFY_TEAM` (host or host:port, port 8781 by default) when it is started by a launcher. It mirrors the index into
`~/.cache/asset-shelf/team/<host>`, fetches pictures as they are shown and pack files when an asset is sent, and opens
in member mode. The same server keeps maps and props that teammates publish from other tools.

### From the command line

`shelf` (beside the app in a release; `dotnet run --project cli/Shelf --` in a checkout) searches the same library,
shows a pack or an asset, and pulls an asset into a project, with a line in `AssetShelf.provenance.jsonl` and the
pack's licence text beside it:

```sh
shelf find sky dome                                     # one answer: what your project has, then the best packs and assets
shelf search tavern table --kind Mesh
shelf search pickaxe --view animations --skeleton mannequin   # clips, by what they are for and their skeleton
shelf search --view logic --feature interaction               # blueprints and widgets whose name fits a game feature
shelf packs --system crafting --fit Good,Maybe                # packs by the features their logic covers, judged for the current project
shelf views                                                    # the views, features and actions, with counts
shelf show <asset id>
shelf pull <asset id> --to ~/my-game/assets            # a model file (glTF) with its textures
shelf pull <asset id> --to ~/MyUnrealProject --format unreal
shelf licences --project <project folder> --out THIRD-PARTY-LICENCES.md   # the project's third-party licences: packs, licences, credit lines, sources, dates
```

A pull of a loose file copies models and pictures only (scripts and other files of the pack stay in the library, and
the output says how many), and refuses a pack whose safety scan found something that runs by itself, that was never
scanned, or whose scan could not read all of it (`shelf show` says `not scanned`, `incomplete`, or what was found
with `(incomplete)` after it); `--force` pulls anyway. Nothing is written through a link in the target folder.

`shelf mcp` offers the same commands to AI agents as a Model Context Protocol server on stdin/stdout (tools find,
search, show, packs, views, pull, licences). Add it to an MCP client as the command `shelf mcp`, for example
`claude mcp add asset-shelf -- shelf mcp`. Pull keeps the command's safety check.

**Search by meaning** ("a person wielding a sword", whatever the files are called) is an add-on, `shelf-meaning`
(`addons/ShelfMeaning`, its own download on the release page, `shelf-meaning-<version>-<platform>`),
installed on its own: it runs Google's SigLIP 2 on this computer (downloaded once, about
1.5 GB) over each asset's picture. Asset Shelf and `shelf` carry no model and no AI library; with the add-on beside
`shelf` or on the PATH, `shelf search --meaning "…"` and `--like <asset id>` work, otherwise they say so.
`shelf-meaning embed --pack <id>` reads a pack's pictures once (vectors kept beside its index).
`shelf-meaning tags --pack <id>` then turns the stored vectors into automatic tags (`tags-auto.json` beside the
pack's vectors), which Asset Shelf and `shelf search` read the next time the library loads; only packs with vectors
are done, and only new or re-read ones, and it needs about 2 GB of memory for a few seconds. The labels come from one
list built into the add-on, `addons/ShelfMeaning/labels.txt` (things, materials, styles, themes); changing it and
rebuilding makes every pack's tags again on the next run. In the app, the details pane's **Find similar** button asks
the same add-on (found through `SHELF_MEANING`, beside Asset Shelf, or on the PATH) and shows the nearest assets in the
grid; when the add-on or a pack's vectors are missing it says what to install and run.

`shelf install-skill` adds a Claude Code skill (`skills/asset-shelf/SKILL.md`) so a coding agent in a game project
finds and pulls assets the same way, and never copies from the library by hand.

## Library layout

```
<packs>/<pack>/unreal/Content/...        an Unreal pack (or a whole sample project)
<packs>/<pack>/unreal.manifest           the Epic manifest it was downloaded from (Fab sync, verify_pack.py)
<packs>/removed.json                     packs removed on purpose (title, Fab listing or itch.io game id, date): the syncs do not download them again
<packs>/.shelf-lock                      there while a job changes the library: who holds it, and since when
<packs>/.shelf-lock.take                 there for a moment while a job takes over a lock that a crash left behind
<packs>/<pack>/raw/<format>/...          loose model files and archives (unpacked beside themselves; an archive over the
                                         unpack limits, 128 GiB per pack, 32 GiB per file, 500,000 files and folders per
                                         archive, is left packed and named in the index log)
<packs>/added_<name>/raw/<format>/...    a folder or archive you added yourself (tools/add_pack.py)
<library>/inbox/, inbox/added/           beside the packs folder: what you put in inbox/ is added as packs, then moved to added/
<index>/<pack>/index.json                one entry per asset: class, details, dependencies, who uses it, picture
<index>/<pack>/thumbs/                   pictures
<index>/<pack>/pack.json                 store data: title, seller, licence, url, description, cover, gallery
<index>/<pack>/safety.json               the safety scan's level and findings (complete: false when part of the pack could not be read:
                                         no verdict then, but its findings are still shown); gone while the pack holds files no scan has seen
<index>/<pack>/tags-auto.json            tags guessed from the pictures (shelf-meaning tags)
```

## Tools

| Script | Does |
|---|---|
| `tools/index_library.py` | scans, then indexes every pack that has no index yet (`--kind unreal|raw`, `--redo <list>`); holds the library's lock for the run (exit code 3 when another job has it) and leaves removed packs alone |
| `tools/ShelfIndex` | indexes one Unreal pack without Unreal (CUE4Parse; only the files' headers are read); `export --job` writes a mesh, character or animation as .glb, its textures as PNG and how its materials use them (materials.json), also without Unreal |
| `tools/index_raw.py` | indexes one pack of loose files with headless Blender; unpacks its archives within limits |
| `tools/safety_scan.py` | lists what in a pack can run code (startup scripts, binaries, shortcuts, C++, plugins, engine scripts, config commands, links that open anything but a web page) and what it could not look into (archives it does not open, folders it could not read) |
| `tools/add_pack.py` | adds your own folder or archive (.zip, .7z, .rar) as a loose-file pack, or everything in the library's `inbox/` with `--inbox`; never follows links, never writes over a pack |
| `tools/export_fbx.py` | exports one Unreal asset to FBX and its textures, in a small throwaway project; `--open` shows it in Unreal's own editor instead (Open in Niagara) |
| `tools/fab_sync.py` | Epic sign-in and the Fab library sync |
| `tools/itch_sync.py` | itch.io sign-in and library sync; a renamed game stays in its folder, `--failed <file>` lists the packs that failed, a `--free` game that was removed comes off the removed list when it is in the library |
| `tools/sync_safe.py` | what the Fab and KitBash3D syncs share: the safe swap of an updated pack, files written whole, redirects without the sign-in headers, disk-space and size limits, the failure report; and what every download tool uses: a pack whose files were replaced loses the safety verdict of the old ones |
| `tools/free_catalog.py` | builds the catalog behind File > Browse free assets… (the Free Game Dev Assets catalog, Poly Haven, ambientCG); downloads no assets |
| `tools/check_updates.py` | asks Fab and itch.io what is new or updated, downloads nothing; `scripts/install-nightly-check.sh` runs it each night (Linux) and the File menu shows the counts |
| `tools/kitbash_sync.py` | the KitBash3D kits you bought, downloaded with your browser session (command line only) |
| `tools/removed.py` | the library's removed list (`<packs>/removed.json`: by folder name, Fab listing or itch.io game id), which the three syncs above leave alone; a free pack added again by hand comes off it |
| `tools/library_lock.py` | one writer at a time in a library (`<packs>/.shelf-lock`, and `.shelf-lock.take` while a leftover lock is taken over), for the tools above and the app |
| `tools/verify_pack.py` | checks a downloaded Fab pack against its manifest (also "Verify files" on a pack's page) |
| `tools/picture_report.py` | which assets have a picture, and from where |

Run heavy ones under a memory cap, for example `systemd-run --user --scope -p MemoryMax=6G -p MemorySwapMax=0 ...`.

`tests/run-all.sh` runs every check with one command: the scripts and C# check projects in `tests/` (the command
line, `shelf mcp` and `shelf licences`, the library load and caches, the app's library jobs and lock, pack actions,
adding a pack, the index driver, automatic tags, Send to Godot and Find similar, the Blender side, release checksums)
and each Python tool's own check (`python3 -I tools/<tool>.py --self-check`, no network needed). A check says
"skipped" when a program it needs, such as Blender, is missing. The team server has its own two, `server/test.sh` and
`server/test-lfs.sh`.

## Notes

- **Licences.** Asset Shelf shows each pack's licence as the store states it; reading and following it is up to you.
  Store-bought assets may not be redistributed: keep your library out of public repositories.
- **Fab sync** uses the Epic launcher's sign-in and Fab's launcher endpoints, as legendary and Heroic do. They are not
  documented by Epic and can change. The launcher client credentials in `fab_sync.py` are the public ones those
  projects use; your own token is kept in the system keyring where `secret-tool` (libsecret) is installed. Where it
  is not (Windows, macOS, a Linux without it) the token is kept unencrypted in a file in your user folder,
  `~/.config/asset-shelf/epic.json` (`%USERPROFILE%\.config\asset-shelf\epic.json` on Windows): on Linux and macOS
  only your account can read it, on Windows it has the folder's own permissions, and in both cases any program running
  as you can read it. `fab_sync.py logout` deletes it. From the command line, `sync --engine 5.4` picks the build for
  your Unreal version for new packs (the newest build listing it, else the newest for an older Unreal), and
  `--failed <file>` lists the packs that failed.
- **itch.io sync** uses itch.io's public API with your API key, kept the same way: in the keyring where `secret-tool`
  is installed, otherwise unencrypted in `~/.config/asset-shelf/itch.key`. Delete that file to remove the key.
- **KitBash3D sync** (`tools/kitbash_sync.py`, command line only) has no public API to use: it asks the site what its
  own Download button asks, with the session of your browser, kept in the keyring where `secret-tool` is installed and
  otherwise unencrypted in `~/.config/asset-shelf/kitbash.key`. It can stop working when the site changes. A kit is
  limited to 200 GB of downloads and 300 GB unpacked (constants at the top of the tool), `--failed <file>` lists the
  kits that failed, and `--only` must be the last option. Mind your licence tier before putting those kits in a shared
  library.

## Contributing

Contributions are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md).

## License

MIT, see `LICENSE`. Third-party parts and their licences are listed in `NOTICE.md`.
