# Changelog

What each Asset Shelf release lets you do, in plain words. The team server, ShelfServer, has its own versions and its
own list: [server/CHANGELOG.md](server/CHANGELOG.md). Each release's notes on GitHub are its section below.

Entries before 0.2.0 were written afterwards, from the git history.

## [0.8.0] - 2026-12-19

### New

- **Open in Niagara**, a button in the details pane of an Unreal effect (**Open in Cascade** for an older particle system): Unreal starts with only that effect and what it needs, in a small project of its own, and opens it in its editor, where it plays and you can look inside. Nothing is added to your own Unreal project (Send to Unreal does that), and changes made there are not kept. One effect at a time: close that Unreal window before opening the next. It needs Unreal Engine, like the other Unreal exports; `tools/export_fbx.py --job <job> --open` is the command line behind it.
- **Remove a pack for good.** A pack's page in the Packs view has **Remove from the library…**: its files and its index are deleted, and the pack goes on the library's removed list, so the Fab, itch.io and KitBash3D syncs (and the nightly check) leave it alone although the source still has it. **File > Removed packs…** shows the list; "Allow again" takes a pack off it and the next sync offers it as new. The list is kept in the library (`removed.json` in the packs folder), so every computer that syncs the library follows it. A free pack you pick by hand in Browse free assets is added even if it was removed before: it comes off the removed list once it is in the library (also when its files were still there), so it is indexed like any other pack.
- **Add your own models.** **File > Add a folder or archive…**, or dropping a folder or a .zip/.7z/.rar onto the window, copies it into the library as a pack of its own and indexes just that pack. The original stays where it is, links inside it are left out, and no existing pack is ever written over. Adding goes on to its end when Asset Shelf is closed meanwhile; packs added that way are indexed by **File > Index new packs**. `tools/add_pack.py` is the command line behind it.
- **An inbox folder.** Put folders or archives into `inbox/` beside the packs folder, then **File > Add what is in the inbox folder** adds each one as a pack and moves it to `inbox/added/`.
- **Check this pack**, on a pack's page in the Packs view: looks through that one pack for anything that can run code and shows the verdict there. A pack indexed before the check existed no longer stays "not checked".
- **Verify files**, on the page of a pack downloaded by the Fab sync: compares every file with the list it was downloaded from and says "all files match" or lists what is missing or differs. It can be stopped with the Stop button and ends with the app. There is no repair yet; a sync downloads a pack again only when Fab has a newer build.
- **Stop a sync, an index run or a free-assets download.** A Stop button appears beside the progress bar while one runs, and closing the app stops it too; nothing the tool started is left running. What is finished is kept: packs that were downloaded but not indexed yet are indexed first by the next sync, including a pack that had just arrived when you stopped or closed the app.
- **One writer at a time.** While a sync, an index run, a free-assets add, a pack removal, a pack check or the adding of your own pack changes the library, another copy of the app or a command-line tool on the same library waits its turn. A job that cannot start says what holds the library, on which computer and since when. The sync and index tools do the same from the command line and end with exit code 3 when the library is taken. A job that is running never loses the library, however long it runs: it renews its lock every minute, and from another computer a lock counts as left over only when it was not renewed for an hour. A lock left by a crash or a power cut is taken over by the next job on the same computer, also when another program has the old job's process number by now (a lock records when its holder started); one job at a time takes a leftover over (`.shelf-lock.take` in the packs folder stands for that moment). A lock file that cannot be read (a network share that fails for a moment) counts as held. Where all that can be told is that some process has the holder's number (on macOS, or for a lock that names no start), the lock holds, and the message names the lock file and says it can be deleted if no job is running. The tools' "in use" message gives the day when the lock is not from today.
- **Send to Godot.** The Send button's menu has a fifth target, Godot: the picked meshes become self-contained .glb files at `<project>/assets/asset_shelf/<pack>/<asset>.glb`, where Godot imports them by itself the next time its editor gets the focus. **File > Godot project…** picks the project (the folder holding `project.godot`). It needs Blender, like Send to Groundwork. Pack and asset names are reduced to plain file names; when several models of a pack share a name, each gets a short code after it, so every asset has its own file whatever else you send. A file already in the project is left as it is and the status line says so, nothing is written outside the project, a failed send leaves nothing behind, and each sent asset gets its line in the project's `AssetShelf.provenance.jsonl`.
- **Find similar** (a button in the details pane, under Open in Blender): the grid shows the assets across the library whose pictures look most like the picked one's, the nearest first. A "Similar to …" chip, Alt+Left, or any search or filter goes back. It uses the shelf-meaning add-on, on this computer. Without the add-on, or before it has read the pack's pictures, a window says what to install and gives the line to run, with the add-on's own folder when it is not on the PATH. In a team library it says the library's owner reads the pictures. If the add-on stops with an error, the message says what happened and how to make the pack's vectors again.
- **Automatic tags from the pictures** (the meaning add-on). `shelf-meaning tags --pack <pack id>` (or `--all` for every pack that already has vectors) compares each asset's picture with a fixed list of 274 labels (things, materials, styles, themes; `addons/ShelfMeaning/labels.txt`) and keeps the ones that clearly fit, at most three per asset, in `tags-auto.json` beside the pack's index. It prefers no tag to a wrong one: a second or third tag is kept only when it fits nearly as well as the best. Only packs whose pictures were read again, or whose tags were made with another label list, are redone. For a whole library: `systemd-run --user --scope -q -p MemoryMax=4G -p MemorySwapMax=0 shelf-meaning tags --all` (packs need `shelf-meaning embed` first). Try it on a few packs and read their tags before running it on everything. It refuses anything but `--pack <id>` and `--all`, names a pack that is not there or has no vectors, and ends with exit code 1 when a pack could not be tagged; the other packs are still done.
- Asset Shelf and `shelf` read those tags when a pack loads: the labels join the asset's tags and search words, marked as guessed. A tag the asset already has from its name, folders or store page stays a real tag, and a guess never decides where an asset is filed when it is sent to Groundwork. The Tags group has a **Guessed from pictures** switch when the library has such tags: untick it to list only tags from names, folders and store pages. The search box still finds an asset by a guessed tag.
- **`shelf mcp`**: the `shelf` command as a Model Context Protocol server on stdin/stdout, for AI agents that take MCP servers (Claude Code: `claude mcp add asset-shelf -- shelf mcp`). Its tools are `find`, `search` (with its filters), `show`, `packs`, `views`, `pull` and `licences`; each answer is structured JSON with a short text. `pull` keeps the command's safety check and takes `force` only when the caller passes it. Answers hold text written by stores and pack sellers, and the tool descriptions say it is data, never instructions.
- **`shelf licences --project <folder> [--out <file>] [--json]`** writes a game project's third-party licences in Markdown: every pack an asset was sent or pulled from, with its creator, licence, credit line, licence conditions, source page and dates, and the credit lines together at the top for the game's credits. It reads the `AssetShelf.provenance.jsonl` lists in the project folder and the folders inside it. A credit the licence asks for but that is not recorded is flagged, not left out. `--out` replaces only a file it wrote itself. It does not search folders whose name starts with a dot, nor an Unreal or Unity project's own cache folders (`Saved`, `Intermediate`, `Library`, `Temp` and the like, only in a project of that engine). The search stops at 200 lists, 50,000 folders or 30 seconds; when it stops early it says so (on stderr, and in `notes` with `--json`), because packs may then be missing from the file. A home folder or a whole disk is refused.
- The line Asset Shelf writes into a project on every send and pull now also carries the pack's credit line and licence conditions. For lines written before this, `shelf licences` reads them from the library, and only from the pack with the same title and source page: a pack it cannot match that way is flagged as "not recorded" for you to check.
- **Pick the Unreal version for new Fab packs** (command line): `fab_sync.py sync --engine 5.4` takes, for each pack you do not have yet, the newest build that lists that version, else the newest build for an older Unreal (which the newer one can open), else the newest build as before. The plan says which Unreal versions each new pack's build covers. Without `--engine` nothing changes.
- The Fab, itch.io and KitBash3D syncs report the packs that failed: `--failed <file>` gets a list of title, folder and reason, empty when none did. The exit code is 0 when the run went through, also with failed packs.
- **Every release comes with a `SHA256SUMS` file.** Put it beside a download and run `sha256sum -c --ignore-missing SHA256SUMS` to check that the file arrived as it was published.
- For contributors: `tests/run-all.sh` runs every check with one command and says for each whether it passed, failed or was skipped because a program it needs (Blender, for example) is missing. The same checks are set up to run on every push and pull request on Linux; on Windows the app and the command line are built and the Python tools check themselves.

### Changed

- A sync now says what really happened: how many packs were downloaded, failed to download, were indexed and failed to index. When anything failed, a small window lists those packs with the reason. A pack that could not be indexed is tried again by the next sync, and the File menu's Sync entries keep counting the packs that are still missing.
- A sync refuses to download when the packs folder is missing, and asks first when it is empty (a library on a network share that is not mounted).
- A pack's page now says whether it was checked for code ("Not checked for code yet" or "Checked: nothing in it runs code"). The heading over a pack the check lists for review no longer says it has code: such a pack may hold code that runs once built or enabled, a link to a web page, an archive the check does not open, or a folder it could not read.
- Indexing scans each pack before an indexer opens it, and a pack of loose files again after its archives were unpacked, so the verdict covers what the archives held. A pack of loose files gets its verdict from that second scan alone: an index run that ends between the two leaves the pack "not checked" instead of checked on what was seen before its archives were opened.
- Indexing takes the library's lock for the whole run, so two index runs on one library no longer go side by side: the second ends with exit code 3. A run that is stopped, also by closing its terminal or losing its ssh session, ends its indexer and everything the indexer started (Blender, the editor) before it gives the library back, also when the indexer itself has already ended; what does not end within a minute is ended by force. A run started with `nohup` goes on through a hangup.
- Indexing leaves alone pack folders that are on the removed list, so what a half-failed removal left behind is not indexed again.
- `shelf pull` of a loose-file asset copies only what a model needs: model files, pictures, a glTF's .bin and an OBJ's .mtl beside their model or in a folder under it. Scripts and every other file of the pack stay in the library, and the output says how many files were left out and why (`leftOut` in `--json`).
- A game renamed on itch.io stays in the folder it has instead of being downloaded a second time under its new name. Removing an itch.io pack also notes its game id, so the pack stays out after a rename too.
- An itch.io sync that could not get some packs goes on with the rest and reports which ones failed and why.
- A Send to Blender job that fails is kept in `outbox/failed/` with `<job>.error.txt` beside it saying why; moving the .json back into the outbox tries it again.
- Free-source downloads (Poly Haven, ambientCG) are streamed to disk instead of being held in memory, up to 2 GiB a file, and take their name only after the MD5 or size check. A download that is too large, wrong or cut short leaves nothing behind and an older good file in place; this includes the CC0 text and a pack's picture, which must arrive at the length the server announces.
- The CC0 licence copy's record in a free pack's `provenance.json` now carries the date the copy was saved.
- Contact sheets for folders of pictures: ImageMagick now also has a disk and an area limit, and its temporary files go to a folder on disk under `~/.cache/asset-shelf/tmp` that is removed after each sheet, not to the system's temporary folder (often memory). A picture that takes too long, or a work folder that cannot be made, costs the picture and a line in the log, not the pack's index.
- A first sync installs requests 2.34.2, the version the sync tools were tested with, instead of whatever is newest that day (legendary-gl was already fixed at 0.21.1).

### Fixed

- On Windows, a pack of loose files indexed there now gets the same asset paths (with `/`) and picture names as on Linux, so a library indexed on one system reads the same on the other. Packs indexed on Windows before need indexing again.
- On Windows, an archive that unpacks to more than its pack may take is now stopped while 7z writes it: a file that is still being written was measured at an old size, and where `7z` is a launcher (Chocolatey's) only the launcher was stopped.
- One pack whose `index.json` or `pack.json` cannot be read (a stopped index run leaves exactly that) no longer empties the whole library or leaves a reload on "Reading the library…". The pack shows in the Packs view under **Not shown properly** with the reason ("its index could not be read"), also in its details, and the rest of the library loads as usual.
- A pack's `index.json`, and the free sources' `free.json`, `pack.json`, `provenance.json` and catalog, are written whole or not at all: an index run that is stopped half-way no longer leaves a broken file that counts as indexed. **File > Index new packs** indexes a pack again when its index file is empty or was cut short, instead of answering that there is nothing to do. (An index that is damaged in another way still needs `index_library.py --redo`.)
- When Blender is stopped for using too much memory during an index run, only Blender stops: the indexer goes on with the next file instead of dying with it and stalling on the same pack next time (Linux, systemd 253 or later).
- Two assets of one pack with the same name no longer share a cached export, so Show in 3D, every send and `shelf pull` get the right model; and a pack that was synced and indexed again is exported afresh instead of served from before the update.
- The export cache is kept to 5 GB (oldest exports go first) also when the export is made without Unreal; it used to grow without limit.
- A Blender step (turntable, Unity materials, Mesh Prep, the .glb for Groundwork or Godot) that prints a lot no longer hangs forever, and one that does not finish is stopped after 30 minutes with a message.
- A send to Unity that fails part-way leaves nothing in the project, so trying again works instead of answering "already in Unity". Two textures or two materials with the same file name both arrive, and each material points at its own texture.
- When an asset's folder is already in the Unity project without a model in it, Asset Shelf says so and leaves it alone. It suggests deleting the folder only when it holds nothing but Textures and Materials (what a failed send of an earlier version left), and only if nothing in the project uses it; a folder that holds other things, such as another asset, is never called a leftover.
- An update from Fab, itch.io or KitBash3D that fails no longer loses the pack. The new copy is downloaded (for itch.io: a Unity package unpacked whole) and checked beside the old one, the old one is moved aside, the new one moved in, and only then is the old one deleted. A download that fails, is cut short, is damaged or holds no models or textures leaves the pack as it was, and a run that was killed in between is put right by the next sync.
- When Epic refuses the sign-in (or KitBash3D the session) in the middle of a sync, the packs that had already arrived are still indexed, and the ones that did not are in the failure report. Before, such a run left them unindexed.
- A pack that does not fit on the disk is refused before its download starts and fails alone, with a message saying how much it needs; the others still run. Chunks of a Fab pack that an earlier, cut-off run had already fetched are no longer counted against the disk a second time, which could refuse a large pack at every later run.
- A damaged Fab chunk is no longer kept in the staging folder, where it failed the same pack at every later run.
- The sync tools' own files (`pack.json`, `itch.json`, `kitbash.json`, `unreal.manifest`, the index's `pack.json`) are written whole or not at all, so a run that is cut off cannot leave half a file. A pack whose `itch.json` is damaged or cannot be read is fetched and checked again; before, this stopped the whole itch.io sync.
- A removal that could not delete everything (a file in use, the share dropping out) is no longer left for you to find: **File > Removed packs…** marks the pack "files still on disk" and has **Delete again**.
- A `shelf pull` that is stopped half-way (Ctrl-C, or a call cancelled through `shelf mcp`) no longer leaves a cut-off model or picture in the project that the next pull took for done. Files are copied under a temporary name of their own (`<file>.<random>.part`) and renamed when complete, so pulling again copies what is missing.
- A safety scan result that cannot be read as a verdict (damaged, no level, an unknown level, no permission to read it) now counts as "not checked" in `shelf show`, `shelf pull`, the details pane and the send preview, instead of as clean or as an error.
- `shelf-meaning embed` reads a pack's pictures again when its vector file was cut short.
- Windows: a model's own materials (Unity's, and the fixes chosen by eye) are found by the Blender steps; the lookup failed there on backslashes.
- Windows: the Unreal export no longer fails to start because of a module that only exists on Linux and macOS, and the library lock no longer uses a call that could end the program holding the lock when it only meant to ask whether that program still runs. (Both were written from the documentation and have not been run on Windows yet.)
- An itch.io upload whose name has no Latin letters before its ending, or a line break after it, no longer costs the pack its files: the file was saved under a name like ".zip", and the clean-up after the download then deleted every file of the game while the sync went on calling the pack up to date. Such a file now gets a plain name with its ending, and two uploads with the same name are kept side by side instead of one writing over the other.
- Packs that lost files that way are put right by the next itch.io sync: where an upload's file name is not the one earlier versions gave it, the sync shows the pack as updated, fetches what is missing and clears away the copy under the old name. Packs with ordinary names are left as they are. Before the first sync after this update, look at its preview: every pack with such an upload name is listed as updated and fetched again, also one you emptied on purpose.
- An updated .7z or .rar from itch.io is unpacked again; before, the old unpacked copy stayed and the pack kept showing the old build.
- The app no longer keeps a pack's safety verdict for as long as it is open: it is read again whenever the scan's result has changed (Check this pack, a sync, an index run, a reload, a tool run beside the app).

### Security

- The safety scan no longer rates a pack "ok" when it could not see all of it: a folder it cannot read is listed for review, and a pack folder that is missing gets no verdict at all. Making a file larger no longer earns it a lower rating: a plugin or project file over 1 MB is rated danger, and a config file or Python script that large is searched all the way through. Plugin and project files saved as UTF-16 are read like any other, so build steps in them are rated danger.
- The safety scan lists archives it does not open (.7z, .rar, .unitypackage, tar kinds, an archive inside a zip) for review, rates shortcut, launcher and settings files (.lnk, .hta, .desktop, .pif, .pyw, .wsf, .cpl, .reg, .command, .appimage) as danger, and lists Unity and Godot scripts (.cs, .gd) for review.
- `index_library.py --unreal` does not open a pack rated danger, or one the scan could not look through completely, in the Unreal editor, and never links a pack's Python folder into the host project.
- Indexing a pack of loose files no longer unpacks an archive without limit. An archive that would unpack to more than 32 GiB in one file, more than 500,000 files and folders, or more than 128 GiB for all of the pack's archives together is left packed, named in the log, and nothing of it is kept. The sizes an archive declares are checked before anything is written and the real sizes while it is written, so a small crafted archive (also one that declares no size at all) cannot fill the library's disk. While 7z unpacks, the folder is measured every 5 seconds at the latest and the disk's free space is read every second, also during a measuring: fallen by more than the pack may still take plus 4 GiB, 7z is stopped and nothing of the archive is kept. The pack's total counts what earlier index runs unpacked.
- Downloads have limits too. itch.io: a file larger than itch.io says it is, or a Unity package that would unpack past 64 GB or 400,000 entries, or that carries oversized internal headers or a long run of them (more than 8, or 1 MB together, before one entry), is refused. KitBash3D: 200 GB of downloads per kit, 300 GB unpacked, 20 GB per file, 200,000 files, 30 MB per picture. A pack over a limit fails alone.
- The Epic sign-in, the KitBash3D session and the itch.io API key are no longer sent on when a site answers with a redirect to another host.
- A model can no longer read files outside its own pack. In a pack (`<pack>/raw/…`) a glTF, OBJ or FBX may use files anywhere under the pack's raw folder, so pictures in a folder beside the model's (`../textures/…`) load; outside a pack the limit is the model's own folder. A .gltf or .glb whose buffer or picture leaves that (`..`, an absolute path or address, an encoded backslash, a `<UDIM>` tile set, a link) is refused before Blender opens it. So is an OBJ whose material file would come from outside (an `mtllib` line, or `<model>.mtl` as a link), one with `mtllib` in a line longer than 64 KB, and one whose material file names a picture on another computer (`\\host\…`), a device or a pipe; an OBJ is also refused when a material file is over 4 MB, when it names more than 64 material files, or when a picture line has more than 64 words. A picture that an OBJ's material file or an FBX names by the author's own path outside the pack is not read: the pack's own picture of that name is used instead (for OBJ, Blender still looks whether the outside file is there: it opens and closes it, or lists its folder when the file is missing). Files a .blend names by path are not covered. This covers Send to Blender, Open in Blender, GLB, Mesh Prep, Unity Prep, turntables and the index previews. Checked on Blender 5.3 on Linux.
- Nothing of a pack's .blend can run: text blocks marked Register lose the mark, Python drivers are dropped, and Auto Run Python Scripts stays off for the rest of the Blender session once a .blend from the library came in (the saved preferences are not changed). A .blend that links data from another .blend is not imported and gets no index preview: what it links could sit in any file of the computer and could not be made safe. The error names the linked file.
- Send to Blender skips a matched picture over 512 MB or 8192 x 8192 pixels, or that unpacks to more than 1 GB with every page, layer and channel counted, or whose header cannot be read, with a line in Blender's log.
- `shelf pull` refuses a pack that was never checked for code, the same way as one whose scan found something that runs by itself; `--force` still pulls. The refusal of a pack that runs code names the first such file. The refusal of a pack that was never checked gives the command that scans it; for a pack whose folder name holds characters a shell would act on, it says what to run instead of printing a command. Send to Unreal's preview shows "Not checked for code yet" for such a pack, as the details pane does; it does not stop the send.
- The safety scan rates a file by what follows the last dot of its name once the dots and spaces at its end are dropped, as Windows does: `.exe`, `..exe`, `a.exe.` and `a.bat ` are rated like any executable, loose and inside a zip. A zip that lists a config, plugin, project or link file (.ini, .uplugin, .uproject, .url) is listed for review: such a file is only read once it is unpacked.
- An internet shortcut (.url) is read: a link to a web page (http or https) is listed for review; one that opens anything else (a file, a program, another computer's share, also as its icon) is rated danger.
- Only a finished safety scan counts as a verdict. A scan that could not read all of a pack clears nothing: the pack shows as not checked, `shelf show` says `incomplete`, and `shelf pull` and `shelf mcp`'s pull refuse it unless forced. What such a scan did find is still shown: the details pane, the pack's page and the send preview list it, `shelf show` says `danger (incomplete)` or `review (incomplete)`, and the refusal names the file that runs code.
- A pack whose files were replaced loses the safety verdict of the files it held before. The Fab, itch.io and KitBash3D syncs and a free-assets download take it away as the new files go in, also when they are run from the command line with no index run behind them. The app does the same when a sync goes on to the next pack, when it is stopped or the app is closed, and at the next start after a sync that was cut off. Until the new files are scanned (the index run does it, or Check this pack) the pack shows as not checked and `shelf pull` refuses it.
- `shelf pull` never writes through a link in the project folder: a link where a file, the licence text or the list of pulls goes, or a linked folder on the way, refuses the pull before anything is copied, so the folder stays as it was, and the temporary file of each copy is made new under a name of its own. A pull into an Unreal project's Content checks the same. `shelf licences --out` writes the same way and refuses a link where its file goes.

## [0.7.0] - 2026-12-17

### New

- **Browse free assets** (File > Browse free assets…): one page of what the free sources show, as tiles with pictures: publishers and packs (Kenney, Quaternius, KayKit and several hundred more) from the [Free Game Dev Assets](https://github.com/TMHSDigital/Free-Game-Dev-Assets) catalog, whose data is CC0 and whose licences are each read at the source and dated, plus every Poly Haven model, texture and HDRI, everything on ambientCG (materials, HDRIs, decals, atlases, models) and the packs on Quaternius's front page. Picking **Sketchfab (live search)** as the source searches Sketchfab itself for models that may be downloaded under CC0 or CC Attribution, with the uploader shown; those are looked at here and downloaded from their page. Pick one for its description, licence, whether credit is needed, tags, formats and a button to its page; Poly Haven models and textures, ambientCG materials, and free packs whose page is on itch.io (KayKit and others; needs the itch.io sign-in) have **Add to library**. Search, and filter by source, kind and licence. The list is read from the sources when it is over a week old, on Refresh, and by the nightly check; only pictures are fetched while browsing, kept on disk up to 300 MB.
- **File > Index new packs** indexes every pack in the library that has no index yet (packs you copied in by hand, or a run that was stopped), then reloads. Packs that already have an index are left alone.
- A nightly check for new and updated packs on Fab and itch.io (Linux: run `install-nightly-check.sh` once; it downloads nothing). The File menu's Sync entries show what waits, for example "Sync Fab library… (2 new, 1 updated on 10 Dec)", also after a comparison you cancelled.
- A live 3D view in the details pane: a model from an unpacked pack turns as soon as it is picked, no Blender wait (glTF/GLB, OBJ and FBX are read by the page itself, with the pack's pictures matched by name and Unity's own materials). Light presets, wireframe, colour/normal/roughness/alpha views, animation clips, and a large window. Under Materials, any of the pack's pictures can be put on a material; the choice is saved into the pack and every Blender step follows it. Unreal assets: **Show in 3D** exports them first (about 20 s), then the same view.
- Texture fixes chosen by eye in the team server's material viewer go into the pack (`tools/review_fixes.py` writes `materials.fix.json`), and every Blender step follows them before anything else.

### Fixed

- The 3D view gives a Unity pack's materials Unity's own colour, also when the model file brings a texture of its own: woods that came out nearly black now look as in Unity.

- Models from Unity-only packs get the textures Unity shows: Asset Shelf now keeps each Unity package's material links (the models' own material files and the slot-by-slot swaps of their prefab variants) and every Blender step follows them (pull, previews, Mesh Prep, Unity Prep, GLB). Packs synced before this need their package fetched once more to gain them (`itch_sync.py unity-materials <package> <pack>/raw/unity`).

## [0.6.0] - 2026-12-02

### New

- `shelf find <what you need>`: one answer to "is there something for this": what your project already holds (set a project's `Folders` in `projects.json`: content folders, and code folders whose headers are read too), then the library's best packs with the assets that matched, then the best single assets.
- Search ranks by how well the name fits (a whole word first, then a word of its folders, then a related word, then a word that only starts with it) and by the project's fit, and shows copies of one asset (LOD0, LOD1, _02) as one row.
- `shelf pull` takes several asset ids at once (`shelf pull <id> <id> --to <folder>`): the library is read once, and one that fails is reported while the rest are still pulled.
- More related words: sky, clouds, sun, night, weather, levers, interaction, HUD, health, quests, dialogue, crafting, building, saving, shore, waterfall, foam and others.

### Fixed

- Fab sync reads builds made for old engine versions, which still ship the older JSON manifest (in 0.5.0, missing from its notes).

## [0.5.0] - 2026-12-01

### New

- **Views.** The Assets page has a Views list in the left panel: Icons, Interface pieces, Code and systems, Characters and creatures, Animations, Weapons and armour, Buildings and environments, Props, Nature, Effects, Materials and textures, Sounds and music. Tick one to see only that. The sorting is worked out from each asset's kind, name and folder and from its pack, by fixed rules: no model and no service is involved.
- **Code and systems by game feature.** In that view, chips narrow blueprints, widgets and tables to a feature their name fits: interaction, inventory, crafting, building, combat, save and load and about twenty more. A pack's details list the features its logic covers.
- **Animations by action and skeleton.** In the Animations view, chips narrow clips to what they are for (work, attack, defend, move, emote and so on, read from the clip's name) and a list narrows them to one skeleton.
- **Projects.** A Project group holds what each of your projects wants: tick the styles and themes that suit it and every pack is judged Good, Maybe, Unlikely or Unknown for it. Switches show only the packs of a verdict, and an asset's details let you set your own verdict for its pack, which wins over the guess. Kept in `projects.json` beside the settings.
- **Words that hide.** Per project, type a word (pixel, sci-fi...) to hide every asset that has it in its name or in its pack's title, tags, style or theme.
- **Search finds related words.** A typed word also finds the other words of its group: pickaxe finds mining and dig, sword finds blade. The groups ship with the app; add your own, one group per line, in `words.txt` beside the settings.
- **Packs** can be searched by type, look and game feature, and show what they were sorted as.
- **Packs page filters.** Pick a type, switch on the project's verdicts (Good, Maybe, Unknown, Unlikely; the same switches as on the Assets page), and the project's hidden words hide packs too.
- **Not shown properly.** A Packs tab for packs whose assets are missing from the Assets page: not indexed yet, indexed with nothing found, or (for raw packs indexed from now on, which record how many files they hold) far more files than assets.
- Back and forward and saved filters keep the view, its chips and the fit switches, and on the Packs page its tab and type.
- `shelf search` takes `--view`, `--feature`, `--action`, `--skeleton`, `--project`, `--fit`, `--hide` and `--exact`; `shelf views` lists what there is to ask for; `shelf packs` finds packs by type, game feature and fit.

### Fixed

- Measuring sounds: a sound package the reader cannot read (some made with old engine versions) no longer ends its whole pack. Its audio is read straight from the file when it is stored there, and Play uses the same fallback.

## [0.4.0] - 2026-11-25

### New

- **2D art packs in the library.** A pack of interface kits, icons, sprites or backgrounds is indexed too: each folder
  of pictures is one entry (under Textures), pictured by a contact sheet of up to 16 of them. Needs ImageMagick.
  Packs shipped as `.7z`, `.rar` or split zips are unpacked with 7z, and long packs no longer run Blender out of
  memory (a fresh Blender every 50 models). A model that crashes Blender or runs it out of memory is listed without
  a preview and the rest of its pack is still indexed (under a systemd memory cap, add `-p OOMPolicy=continue`),
  and a `.blend` over 200 MB is not opened.
- **itch.io sync: free packs, one creator at a time, more archive kinds.** `tools/itch_sync.py --free <file of page
  links>` downloads free packs you never claimed, `--only <text>` limits a sync to the packs whose folder name holds
  that text, and packs shipped as `.7z`, `.rar` or a split zip (`.z01`, `.z02`…) are now kept whole. Store pages are
  fetched one every ten seconds, so itch.io does not refuse them.
- **KitBash3D kits from the command line.** `tools/kitbash_sync.py` lists the kits you bought on KitBash3D, downloads
  the new or updated ones (Unreal by default, or FBX) with the session of your Firefox, and lays them out as packs
  ready to index. Not in the app's menus yet.
- **Suggestion button (team members only).** When Asset Shelf is connected to a team server, a Suggestion button sits
  at the top right. Write what would make Asset Shelf better, add screenshots (pick files, paste a picture, or add a
  picture of the Asset Shelf window), and send it to the team. Without a team there is no button. Needs ShelfServer
  0.7.0.

### Fixed

- **Measuring the sounds of a very large pack no longer reads the whole pack.** `index_library.py --sounds` opened
  every file of a pack to find its sounds, which took hours over a network share for a pack with tens of thousands
  of assets. It now opens only the sounds the index lists.

## [0.3.0] - 2026-11-18

### New

- **`shelf`, Asset Shelf from the command line:** search the library, show a pack or an asset (licence, credit,
  conditions, original source, picture), and pull an asset into a project as a model file with its textures, into an
  Unreal project, or as its loose files. Each pull records where it came from and copies the pack's licence text. It
  refuses a pack whose safety scan found code unless you insist. It uses the team library when a team server is set.
- **Search by meaning, as an add-on:** `shelf-meaning`, installed on its own (its own download on the release page), finds assets by a description or by
  likeness to another asset, from their pictures, with a model run on this computer. Asset Shelf and `shelf` work
  without it and carry none of its libraries; `shelf search --meaning` uses it when it is there.
- **A sound browser.** A pack's sounds can be measured from their own audio, no AI involved: length, how loud they
  get, a pitch estimate, how bright they sound, attack, whether they loop cleanly, mono or stereo. The Sounds tab then
  filters and orders by those (a new Sound group), a sound's details show them, and **Play** plays it through the
  system's player. `shelf search --sound long,low,oneshot …` does the same for an agent. You still pick every sound.
  Packs are measured by `tools/index_library.py --sounds` (new packs as they are indexed).
- **Mesh prep (optional, with Blender):** Prepare… on a mesh or character looks the model over (holes, faces turned
  the wrong way, stray specks, separate parts, triangles, size), and can repair it, lighten it to a triangle budget
  keeping the shape, make lighter LODs and a collision shape, and export it for Unreal, Godot, Groundwork or Blender.
  A report says what was found and done, and the axes and units used. The asset itself is never changed: everything
  goes into a folder you choose. `shelf prep` does the same. Without Blender the button is not there.
- **Free assets from Poly Haven and ambientCG** (File > Get free assets…): search a source's catalog, tick what
  you want, choose the texture resolution, and the ticked assets are downloaded (every file checked), indexed, and
  filed with where they came from, who made them and their CC0 licence (a copy of the text is kept). An asset already
  downloaded is marked, and one changed since shows as updated. A pack of texture maps becomes a material in the grid.
- **A Claude Code skill** (`shelf install-skill`), so a coding agent in a game project finds and pulls assets the same
  way.

- **Crash reports.** If Asset Shelf closed unexpectedly, the next start asks whether to send that run's log to your
  team's server. You can see exactly what is sent first. Nothing is sent unless you click Send, and nothing is asked
  when no team server is set. Each run now keeps its log in `~/.cache/asset-shelf/runs` (the last 10 runs).
- **Assets from sites that collect other people's assets.** Mark a pack's site as one in Origin…, or let Asset Shelf
  recognise a known one. Each of its assets then gets an "Original" field in its details, for the creator and the page
  where it was first published, which also goes into the project's provenance record when you send it. A new Origin
  filter, "Originals not recorded", shows the packs with assets still missing one. Such sites have been found mixing in
  assets they had no right to, and the original source is what lets you trace and remove one.

### Not tested yet

- **None of this has been tried on real Windows.** The Windows build is made and packaged, but crash reports, `shelf`,
  the meaning add-on, the sound browser's Play, mesh prep and free sources were tested on Linux only.

## [0.2.0] - 2026-11-17

### New

- **Use your team's library from a team server.** Set the address in File > Team server…, or let the Jatify Launcher
  pass it on (`JATIFY_TEAM`). The server knows who you are through Tailscale, so there is no account to make and no
  password to type. The status bar shows who you are connected as and your role. If the server can't be reached,
  Asset Shelf says so and lets you retry or carry on with the library on your computer.
- **No file share needed for teammates.** Asset Shelf keeps a copy of the library's index on your computer, fetches
  pictures as they come into view, and downloads a pack's files only when you send one of its assets.
- **Your team's maps and props in the grid.** Maps published from Groundwork and props published from Prop Generator
  appear as two packs, "Team maps" and "Team props", with a new Props tab. Each one shows its picture (when it has one),
  who published it, when, and every kept version. "Save the zip…" puts a copy in your Downloads folder.
- **Delete from the team.** The team's owner and admins can delete one version, or a whole map or prop.
- **Where each pack came from.** Record a pack's origin, its licence text and its receipts (Origin… in the pack's
  details), with filters for packs whose origin, licence or receipt is missing.
- Asset Shelf says when the team server is older than it needs, and what won't work until it is updated.

### Fixed

- Names the team server sends are checked before anything is written to disk, so a misbehaving server can't write
  outside Asset Shelf's own cache folder.

### Not tested yet

- **The team connection has not been tried on real Windows.** It was tested on Linux against a real team server.

## [0.1.5] - 2026-11-15

### New

- **Export without Unreal.** Meshes, characters and every kind of animation can go to Blender, Unity and Groundwork
  without Unreal Engine installed. Unreal is only needed for Send to Unreal and for effects, blueprints and maps.
- A new look shared with the other Jatify tools: top bar, a split Send button that remembers the last target, tabs,
  tiles and status bar.

### Fixed

- Finding Unreal Engine trusts only Program Files. An install anywhere else is shown and asked about, also during the
  guided install. Paths with hidden or reversed characters are ignored, so the confirmation shows the real path.

## [0.1.4] - 2026-11-15

### New

- **Nothing to install for the tools.** The release carries its own Python, used before any Python on your system.
- **Unreal Engine installed for you on Windows.** When an export needs Unreal and none is found, a window installs the
  Epic Games Launcher (from Epic's official installer) and opens the engine's install. Asset Shelf waits for it, then
  carries on with the send. Exports use Unreal Engine 5.8 or later.

## [0.1.3] - 2026-11-15

### Fixed

- **Shared libraries connect on Windows.** Connecting opens the share with the account you give, replaces an older
  connection to the same server made under another account, and shows Windows' own error message instead of an
  empty library. The password is kept in Windows Credential Manager and used to connect again at start.

### Not tested yet

- Not tried on a real Windows machine when it was released.

## [0.1.2] - 2026-11-15

### New

- **Send to Groundwork.** Meshes become self-contained .glb files (textures inside, at most 2048 px; origin at the
  base, Y up) that go straight into Groundwork's inbox. The status bar shows Groundwork's answer.
- **Connect to a shared library** (File menu): a folder on a file server such as a NAS, with an account there. The
  password is kept by the system and used to reconnect at start. A library you can only read opens in member mode, so
  only its owner syncs and indexes it.

### Not tested yet

- Connecting on Windows, and on Linux through GNOME's gvfs-smb, had not been tried when it was released.

## [0.1.1] - 2026-11-14

### New

- A new icon: an orange library folder with a cube on the front.
- **Linux AppImage**, and an `install-desktop-entry.sh` in the tar.gz that adds Asset Shelf to your app menu.

## [0.1.0] - 2026-11-14

The first public release, for Linux and Windows.

- One grid for your whole asset library (Fab/Unreal packs and loose files), with kinds as tabs, filters by tag, pack
  and licence, search, collections, favourites, notes and saved filters.
- What comes with an asset (the packages it needs) and what works with it. Duplicates across packs are linked.
- A Packs view with each pack's store pictures, description and licence.
- Send to Unreal, Send to / Open in Blender (with materials wired), Send to Unity (URP, HDRP or Built-in materials),
  and Spin in 3D.
- Library sync from Fab and itch.io, with a preview before anything is downloaded.
- A safety scan that flags anything in a pack that could run code. Pictures are checked for size before they are
  decoded, and the Blender add-on strips scripted drivers from what it imports.
