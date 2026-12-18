# Changelog

What each Asset Shelf release lets you do, in plain words. The team server, ShelfServer, has its own versions and its
own list: [server/CHANGELOG.md](server/CHANGELOG.md). Each release's notes on GitHub are its section below.

Entries before 0.2.0 were written afterwards, from the git history.

## [Unreleased]

### New

- **Remove a pack for good.** A pack's page in the Packs view has **Remove from the library…**: its files and its index are deleted, and the pack goes on the library's removed list, so the Fab, itch.io and KitBash3D syncs (and the nightly check) leave it alone although the source still has it. **File > Removed packs…** shows the list; "Allow again" takes a pack off it and the next sync offers it as new. The list is kept in the library (`removed.json` in the packs folder), so every computer that syncs the library follows it. A free pack you pick by hand in Browse free assets is added even if it was removed before.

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
