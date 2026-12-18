// Checks Send to Godot's placement rules (safe names, one name per asset whatever else is picked, inside the project,
// no overwriting, nothing left when a send fails) and how Find similar reads the shelf-meaning add-on's answer and says
// what to install or run without it, or when it stops with an error.
// Run: tests/app-extras-check.sh   (arguments: [a scratch folder] [--engines])
// --engines also turns a made-up model into a .glb with Blender and imports it with Godot, headless; each is skipped
// when not installed. Nothing here needs the network, a library or a display.
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AssetShelf;

string scratchRoot = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "asset-shelf", "scratch");
string s = Path.Combine(scratchRoot, $"app-extras-check-{Environment.ProcessId}");
Directory.CreateDirectory(s);
try
{
    Names();
    await Placement();
    await OneNamePerAsset();
    await Similar();
    if (args.Contains("--engines"))
    {
        await Engines();
    }

    Console.WriteLine("all passed");
    return 0;
}
catch (Exception e)
{
    Console.WriteLine(e is CheckFailed ? e.Message : $"FAIL {e}");
    return 1;
}
finally
{
    Directory.Delete(s, recursive: true);
}

void Names()
{
    Check(GodotSender.Safe("My Pack: Trees & Rocks!") == "My_Pack_Trees_Rocks", "a pack's title becomes a plain folder name");
    Check(GodotSender.Safe("../../etc/passwd") == "etc_passwd", "a name with ../ in it loses its dots and slashes");
    Check(GodotSender.Safe(".hidden") == "hidden" && GodotSender.Safe("-rf") == "rf", "no dot or dash in front (Godot skips dot files)");
    Check(GodotSender.Safe("") == "asset" && GodotSender.Safe("...") == "asset" && GodotSender.Safe("///") == "asset", "an empty name still gives a file name");
    Check(GodotSender.Safe("nul") == "_nul" && GodotSender.Safe("COM1.backup") == "_COM1.backup" && GodotSender.Safe("console") == "console", "Windows' device names are not used as they are");
    Check(GodotSender.Safe(new string('a', 300)).Length == 80, "a long name is cut");
    foreach (string nasty in new[] { "a/b", @"a\b", "a\0b", "a\nb", "..", "~", "$(boom)", "a b.", "rock.glb/../../x", "C:\\Windows", "ąęść", " x " })
    {
        string t = GodotSender.Safe(nasty);
        Check(t.Length is > 0 and <= 80 && t.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') && t[0] is not ('.' or '-') && t[^1] != '.', $"safe name for {new string([.. nasty.Select(ch => ch is >= ' ' and < (char)127 ? ch : '?')])}");
    }
}

async Task Placement()
{
    string outside = Dir("outside"), project = Dir("game");
    Check(Throws<InvalidOperationException>(() => GodotSender.Destination(project, "Pack", "Rock")), "a folder without project.godot is refused");
    File.WriteAllText(Path.Combine(project, "project.godot"), "config_version=5\n");
    string packs = Path.Combine(project, "assets", "asset_shelf");
    Check(GodotSender.Destination(project, "Pack One", "SM_Rock") == Path.Combine(packs, "Pack_One", "SM_Rock.glb"), "an asset goes to assets/asset_shelf/<pack>/<asset>.glb");
    Check(GodotSender.Destination(project + Path.DirectorySeparatorChar, "../..", "../../../evil") == Path.Combine(packs, "asset", "evil.glb"), "names that climb out stay inside the project");
    Check(GodotSender.ResPath(project, Path.Combine(packs, "Pack_One", "SM_Rock.glb")) == "res://assets/asset_shelf/Pack_One/SM_Rock.glb", "the path as Godot names it");
    Check(!Directory.Exists(Path.Combine(project, "assets")), "working out where a file goes writes nothing");

    // a send that works: built beside the destination in a folder Godot does not read, then moved in
    string seenAt = "";
    bool seenIgnore = false, seenDestination = true;
    var (file, written) = await GodotSender.PlaceAsync(project, "Pack One", "SM_Rock", async glb =>
    {
        seenAt = glb;
        seenIgnore = File.Exists(Path.Combine(Path.GetDirectoryName(glb)!, ".gdignore"));
        seenDestination = File.Exists(Path.Combine(packs, "Pack_One", "SM_Rock.glb"));
        await File.WriteAllTextAsync(glb, "first");
    });
    string packDir = Path.Combine(packs, "Pack_One");
    Check(written && file == Path.Combine(packDir, "SM_Rock.glb") && File.ReadAllText(file) == "first", "a sent asset is in the project");
    Check(Path.GetDirectoryName(Path.GetDirectoryName(seenAt)) == packDir && Path.GetFileName(Path.GetDirectoryName(seenAt))!.StartsWith('.') && seenIgnore && !seenDestination,
        "it is built beside the destination, in a hidden folder with .gdignore, and the file appears only when complete");
    Check(Directory.GetFileSystemEntries(packDir).SequenceEqual([file]), "nothing but the asset stays in the pack's folder");

    // never overwritten: the file there stays, and nothing is even built
    bool built = false;
    (file, written) = await GodotSender.PlaceAsync(project, "Pack One", "SM_Rock", glb =>
    {
        built = true;
        return File.WriteAllTextAsync(glb, "second");
    });
    Check(!written && !built && File.ReadAllText(file) == "first", "a file already in the project is left as it is, and the caller is told");

    // one that appears while ours is being built is not replaced either
    string raced = Path.Combine(packDir, "SM_Tree.glb");
    Check(await ThrowsAsync<IOException>(() => GodotSender.PlaceAsync(project, "Pack One", "SM_Tree", async glb =>
    {
        await File.WriteAllTextAsync(raced, "someone else's");
        await File.WriteAllTextAsync(glb, "ours");
    })) && File.ReadAllText(raced) == "someone else's", "a file that appeared during the build is not replaced");
    Check(Directory.GetFileSystemEntries(packDir).Order().SequenceEqual(new[] { file, raced }.Order()), "and nothing of ours is left beside it");

    // an injected failure: no half-made file, no hidden folder, and the folders made for it are gone again
    Check(await ThrowsAsync<InvalidOperationException>(() => GodotSender.PlaceAsync(project, "Pack Two", "SM_Broken", async glb =>
    {
        await File.WriteAllTextAsync(glb, "half");
        throw new InvalidOperationException("the export failed");
    })), "a failed build is reported");
    Check(!Directory.Exists(Path.Combine(packs, "Pack_Two")) && Directory.GetFileSystemEntries(packs).SequenceEqual([packDir]), "a failed send leaves nothing in the project");
    Check(await ThrowsAsync<InvalidOperationException>(() => GodotSender.PlaceAsync(project, "Pack One", "SM_Empty", _ => Task.CompletedTask))
        && Directory.GetFileSystemEntries(packDir).Length == 2, "a build that wrote nothing is a failure, and the pack's other assets stay");
    string fresh = Dir("fresh");
    File.WriteAllText(Path.Combine(fresh, "project.godot"), "config_version=5\n");
    Check(await ThrowsAsync<InvalidOperationException>(() => GodotSender.PlaceAsync(fresh, "Pack", "SM_Broken", _ => throw new InvalidOperationException("no Blender")))
        && Directory.GetFileSystemEntries(fresh).Select(e => Path.GetFileName(e)).SequenceEqual(["project.godot"]), "in a project without assets/, a failed send does not leave the folder");

    // a link on the way would put the file outside the project
    try
    {
        string linked = Dir("linked");
        File.WriteAllText(Path.Combine(linked, "project.godot"), "config_version=5\n");
        Directory.CreateSymbolicLink(Path.Combine(linked, "assets"), outside);
        Directory.CreateSymbolicLink(Path.Combine(packs, "Linked_Pack"), outside);
        bool refused = await ThrowsAsync<InvalidOperationException>(() => GodotSender.PlaceAsync(linked, "Pack", "SM_Rock", glb => File.WriteAllTextAsync(glb, "x")))
            && await ThrowsAsync<InvalidOperationException>(() => GodotSender.PlaceAsync(project, "Linked Pack", "SM_Rock", glb => File.WriteAllTextAsync(glb, "x")));
        Check(refused && Directory.GetFileSystemEntries(outside).Length == 0, "nothing is written through a linked folder to outside the project");
    }
    catch (Exception e) when (e is UnauthorizedAccessException or IOException && OperatingSystem.IsWindows())
    {
        Console.WriteLine("skipped: links cannot be made here");
    }
}

// The file name belongs to the asset: packs hold a model.fbx in every folder, and names a file name here cannot hold.
async Task OneNamePerAsset()
{
    var pack = new Pack { Id = "Kit_1", Title = "Kit", FilesDir = Dir("kit"), IndexDir = Dir("kit-index") };
    var second = new Pack { Id = "Kit_2", Title = "Kit two", FilesDir = pack.FilesDir, IndexDir = pack.IndexDir };
    Item a = Make(pack, "fbx/chair/model.fbx"), b = Make(pack, "fbx/table/model.fbx"), c = Make(pack, "fbx/lamp/Model.fbx"), rock = Make(pack, "fbx/rock.fbx");
    Item wood = Make(pack, "fbx/\u6728.fbx"), stone = Make(pack, "fbx/\u77f3.fbx"), elsewhere = Make(second, "fbx/chair/model.fbx");
    Item picture = Make(pack, "textures/rock.png", "Texture2D"), mesh = Make(second, "/Game/Kit/SM_Wall", "StaticMesh", raw: false), body = Make(second, "/Game/Kit/SK_Wall", "SkeletalMesh", raw: false);
    string tail = new('x', 90);
    Item long1 = Make(pack, $"fbx/{tail}_one.fbx"), long2 = Make(pack, $"fbx/{tail}_two.fbx");
    Item[] library = [a, b, c, rock, wood, stone, elsewhere, picture, mesh, body, long1, long2];

    Check(GodotSender.Takes(a) && GodotSender.Takes(mesh) && !GodotSender.Takes(picture) && !GodotSender.Takes(body), "the send takes meshes and raw models, not a raw pack's pictures");
    Dictionary<Item, string> all = GodotSender.Names(library, library);
    Check(new[] { a, b, c }.All(i => Regex.IsMatch(all[i], "^model_[0-9a-f]{8}$", RegexOptions.IgnoreCase)) && new[] { all[a], all[b], all[c] }.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3,
        "models of one name in a pack (also when only upper and lower case differ) each get their own file name");
    Check(GodotSender.Names([b], library)[b] == all[b] && GodotSender.Names([b, c], library)[b] == all[b] && GodotSender.Names([a, b], library)[b] == all[b],
        "an asset's file name is the same whatever else is picked");
    Check(all[rock] == "rock" && all[elsewhere] == "model" && all[mesh] == "SM_Wall", "a name that is the only one in its pack stays plain (a picture of the same name, or another pack's model, does not count)");
    Check(all[wood] != all[stone] && all[wood].StartsWith("asset_", StringComparison.Ordinal), "names that reduce to the same file name are told apart");
    Check(all[long1] != all[long2] && all.Values.All(n => n.Length <= 80 && GodotSender.Safe(n) == n), "long names stay apart, within 80 characters, and are safe file names as they are");

    // what went wrong before: chair/model sent, then table/model alone was "already in the project" and never went in
    string project = Dir("names-game");
    File.WriteAllText(Path.Combine(project, "project.godot"), "config_version=5\n");
    async Task<bool> Send(Item i) => (await GodotSender.PlaceAsync(project, i.Pack.Id, GodotSender.Names([i], library)[i], glb => File.WriteAllTextAsync(glb, i.Path))).Written;
    Check(await Send(a) && await Send(b) && await Send(c) && !await Send(b), "a second model of the same name goes in when sent alone; \"already in the project\" is only said of the asset itself");
    Check(Directory.GetFiles(Path.Combine(project, "assets", "asset_shelf", "Kit_1"), "*.glb").Length == 3
        && File.ReadAllText(Path.Combine(project, "assets", "asset_shelf", "Kit_1", all[b] + ".glb")) == b.Path, "and each file holds its own asset");
}

async Task Similar()
{
    var pack = new Pack { Id = "Crates_abc123", Title = "Wooden Crates", FilesDir = Dir("packs"), IndexDir = Dir("index") };
    var other = new Pack { Id = "$(boom)", Title = "Odd", FilesDir = pack.FilesDir, IndexDir = pack.IndexDir };
    Item a = Make(pack, "fbx/crates/a.fbx"), b = Make(pack, "fbx/crates/b.fbx"), c = Make(pack, "fbx/c.fbx"), odd = Make(other, "x.fbx");
    Item[] items = [a, b, c, odd];
    _ = Run.Capped("64M", false, "true");  // Run looks for systemd-run once, on the PATH as it is now (changed further down)

    const string Answer = """[{"id":"Crates_abc123/fbx/c.fbx","score":0.91},{"id":"Gone_1/x.fbx","score":0.9},{"id":"Crates_abc123/fbx/crates/a.fbx","score":0.8},{"id":"noslash","score":0.7},{"id":"Crates_abc123/fbx/crates/b.fbx","score":0.6}]""";
    Check(SimilarSearch.Parse(Answer, items, 200).SequenceEqual([c, a, b]), "the add-on's answer becomes the library's assets, nearest first, without those it no longer has");
    Check(SimilarSearch.Parse(Answer, items, 3).SequenceEqual([c, a]), "the limit is kept");
    Check(SimilarSearch.Parse("[]", items, 200).Count == 0, "an empty answer is no assets");
    Check(Throws<SimilarSearch.Failed>(() => SimilarSearch.Parse("usage: shelf-meaning", items, 200)) && Throws<SimilarSearch.Failed>(() => SimilarSearch.Parse("""{"id":"x/y"}""", items, 200))
        && Throws<SimilarSearch.Failed>(() => SimilarSearch.Parse("""[{"id":7}]""", items, 200)), "an answer that is not the expected list is said so");
    Check(SimilarSearch.Id(a) == "Crates_abc123/fbx/crates/a.fbx", "an asset's id is <pack id>/<path>");

    SimilarSearch.Failed f = SimilarSearch.Explain(1, "warning: something\nshelf-meaning: Crates_abc123/fbx/c.fbx has no vector yet: run shelf-meaning embed on its pack.\n", c);
    Check(f.Setup && f.Command == "shelf-meaning embed --pack Crates_abc123" && f.Message.Contains("has not read the pictures", StringComparison.Ordinal), "missing vectors: the line to run is given");
    f = SimilarSearch.Explain(1, "shelf-meaning: No pack has meaning vectors yet: run `shelf-meaning embed --pack <id>` first.", a);
    Check(f.Setup && f.Command == "shelf-meaning embed --pack Crates_abc123", "no vectors at all: the same");
    f = SimilarSearch.Explain(1, "shelf-meaning: x has no vector yet: run shelf-meaning embed on its pack.", odd);
    Check(f.Setup && f.Command is null && f.Message.Contains("shelf-meaning embed --pack", StringComparison.Ordinal) && !f.Message.Contains("boom", StringComparison.Ordinal),
        "a pack id that is not plain is never handed out as a command to paste");
    f = SimilarSearch.Explain(1, "shelf-meaning: No asset Crates_abc123/fbx/c.fbx.\n", c);
    Check(!f.Setup && f.Command is null && f.Message.Contains("No asset Crates_abc123/fbx/c.fbx.", StringComparison.Ordinal), "anything else the add-on says is passed on");
    f = SimilarSearch.Explain(137, "", c);
    Check(!f.Setup && f.Message.Contains("137", StringComparison.Ordinal), "an add-on that stopped without a word is reported with its exit code");
    f = SimilarSearch.NotInstalled(c);
    Check(f.Setup && f.Message.Contains("release page", StringComparison.Ordinal) && f.Command == "shelf-meaning embed --pack Crates_abc123", "without the add-on: where to get it and what to run");

    // the add-on's own message is the last thing it says: any number of warnings may come before it
    string warnings = string.Concat(Enumerable.Range(0, 80).Select(n => $"warning {n}: a picture could not be read, which is fine for this check\n"));
    f = SimilarSearch.Explain(1, warnings + "shelf-meaning: Crates_abc123/fbx/c.fbx has no vector yet: run shelf-meaning embed on its pack.\n", c);
    Check(warnings.Length > 5000 && f.Setup && f.Command == "shelf-meaning embed --pack Crates_abc123", "missing vectors are still recognised after a long run of warnings");

    // a crash (the add-on only catches its own errors): .NET prints what happened and then the stack
    string frames = string.Concat(Enumerable.Range(0, 60).Select(n => $"   at AssetShelf.Meaning.Step{n}(Item item) in /src/addons/ShelfMeaning/Meaning.cs:line {n}\n"));
    string trace = "Unhandled exception. System.IO.FileNotFoundException: Could not find file '/library/index/Crates_abc123/meaning-model.f16'.\nFile name: '/library/index/Crates_abc123/meaning-model.f16'\n"
        + frames + "--- End of stack trace from previous location ---\n   at AssetShelf.MeaningCli.<Main>(String[] args)\n";
    f = SimilarSearch.Explain(134, warnings + trace, c);
    Check(frames.Length > 4000 && f.Setup && f.Command == "shelf-meaning embed --pack Crates_abc123" && f.Message.Contains("FileNotFoundException: Could not find file", StringComparison.Ordinal)
        && f.Message.Contains("may be incomplete or damaged", StringComparison.Ordinal) && !f.Message.Contains("MeaningCli", StringComparison.Ordinal) && !f.Message.Contains(" at AssetShelf", StringComparison.Ordinal),
        "a crash is reported by what happened, never by a line of its stack, with the line that makes the pack's vectors again");
    f = SimilarSearch.Explain(134, frames, c);
    Check(!f.Message.Contains("AssetShelf.Meaning", StringComparison.Ordinal) && f.Message.Contains("134", StringComparison.Ordinal), "a stack alone is not shown either");

    // in a team library the add-on refuses embed: a member is not told to run it
    Team.Join("127.0.0.1:1", new Team.Me("member", "A member", null));
    try
    {
        SimilarSearch.Failed[] told = [SimilarSearch.Explain(1, "shelf-meaning: Crates_abc123/fbx/c.fbx has no vector yet: run shelf-meaning embed on its pack.", c), SimilarSearch.Explain(134, trace, c), SimilarSearch.NotInstalled(c)];
        Check(told.All(t => t.Setup && t.Command is null && t.Message.Contains("the library's owner", StringComparison.Ordinal) && !t.Message.Contains("Run this", StringComparison.Ordinal)),
            "in a team library the member is told the library's owner makes the vectors, and is given no line to run");
    }
    finally
    {
        Team.Leave();
    }

    // finding the add-on: SHELF_MEANING first; nothing when it is nowhere
    var settings = new Settings();
    string exe = Path.Combine(Dir("bin"), OperatingSystem.IsWindows() ? "shelf-meaning.exe" : "shelf-meaning");
    // the made-up files are under the user's own folder, whose name may hold a space: then no path here is a line to paste
    bool plainHere = Regex.IsMatch(exe, OperatingSystem.IsWindows() ? @"^[A-Za-z]:\\[A-Za-z0-9_.\\-]+$" : "^/[A-Za-z0-9_./-]+$");
    string? pathBefore = Environment.GetEnvironmentVariable("PATH"), meaningBefore = Environment.GetEnvironmentVariable("SHELF_MEANING");
    try
    {
        Environment.SetEnvironmentVariable("PATH", Dir("empty"));
        Environment.SetEnvironmentVariable("SHELF_MEANING", null);
        string? found = SimilarSearch.AddOn(settings);
        Check(found is null || found.Contains("addons", StringComparison.Ordinal), "without the add-on none is found (but a checkout's own build of it)");
        File.WriteAllText(exe, """
            #!/bin/sh
            # a stand-in for shelf-meaning: like <asset id> --limit <n>
            [ "$1" = like ] && [ "$3" = --limit ] && [ "$4" = 5 ] || { echo "usage" >&2; exit 2; }
            case "$2" in
              */fbx/c.fbx) echo "shelf-meaning: $2 has no vector yet: run shelf-meaning embed on its pack." >&2; exit 1;;
              */fbx/crates/b.fbx) printf '%s\n' "Unhandled exception. System.IO.EndOfStreamException: Unable to read beyond the end of the stream." "   at System.IO.Stream.ReadExactly(Span\`1 buffer)" "   at AssetShelf.MeaningCli.<Main>(String[] args)" >&2; exit 134;;
            esac
            echo '[{"id":"Crates_abc123/fbx/c.fbx","score":0.9},{"id":"Crates_abc123/fbx/crates/b.fbx","score":0.5}]'
            """.Replace("\r", ""));
        Environment.SetEnvironmentVariable("SHELF_MEANING", exe);
        Check(SimilarSearch.AddOn(settings) == exe, "SHELF_MEANING names the add-on");

        // the line to run starts the program where it was found: a terminal only finds what is on the PATH
        Check(SimilarSearch.EmbedCommand(pack, exe) == (plainHere ? $"{exe} embed --pack Crates_abc123" : null), "an add-on that is not on the PATH is started by its full path in the line to run");
        Check(SimilarSearch.EmbedCommand(other, exe) is null, "and a pack id that is not plain still gives no line");
        Environment.SetEnvironmentVariable("PATH", Path.GetDirectoryName(exe));
        Check(SimilarSearch.EmbedCommand(pack, exe) == "shelf-meaning embed --pack Crates_abc123", "one on the PATH is started by its name");
        Environment.SetEnvironmentVariable("PATH", Dir("empty"));
        string spaced = Path.Combine(Dir("my tools $(x)"), Path.GetFileName(exe));
        File.WriteAllText(spaced, "");
        f = SimilarSearch.Explain(1, "shelf-meaning: x has no vector yet: run shelf-meaning embed on its pack.", c, spaced);
        Check(SimilarSearch.EmbedCommand(pack, spaced) is null && f.Setup && f.Command is null && f.Message.Contains(Path.GetDirectoryName(spaced)!, StringComparison.Ordinal)
            && f.Message.Contains("embed --pack Crates_abc123\"", StringComparison.Ordinal), "a program path that is not plain is never a line to paste: the folder is named in words");
    }
    finally
    {
        Environment.SetEnvironmentVariable("PATH", pathBefore);
        Environment.SetEnvironmentVariable("SHELF_MEANING", meaningBefore);
    }

    // asking it, the way the app does (under the app's memory cap where the system has one)
    if (OperatingSystem.IsWindows())
    {
        Console.WriteLine("skipped: asking a stand-in add-on (it is a shell script)");
        return;
    }

    if (!await Runs(Run.Capped("64M", false, "true")))
    {
        Console.WriteLine("skipped: asking a stand-in add-on (systemd-run is here but has no user session to run in)");
        return;
    }

    File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    Check((await SimilarSearch.LikeAsync(exe, a, items, 5)).SequenceEqual([c, b]), "the add-on is asked for the picked asset's nearest ones and answers");
    try
    {
        await SimilarSearch.LikeAsync(exe, c, items, 5);
        Check(false, "an asset without a vector is not an answer");
    }
    catch (SimilarSearch.Failed e)
    {
        Check(e.Setup && e.Command == (plainHere ? $"{exe} embed --pack Crates_abc123" : null), "an asset without a vector: the user is told what to run, with the add-on that was asked");
    }

    try
    {
        await SimilarSearch.LikeAsync(exe, b, items, 5);
        Check(false, "an add-on that crashed is not an answer");
    }
    catch (SimilarSearch.Failed e)
    {
        Check(e.Setup && e.Message.Contains("EndOfStreamException", StringComparison.Ordinal) && !e.Message.Contains("MeaningCli", StringComparison.Ordinal)
            && e.Command == (plainHere ? $"{exe} embed --pack Crates_abc123" : null), "an add-on that crashed: what happened, and the line that makes the vectors again");
    }

    Check(await ThrowsAsync<SimilarSearch.Failed>(() => SimilarSearch.LikeAsync(Path.Combine(s, "bin", "not-there"), a, items, 5)), "an add-on that cannot be started is a failure with a message, not a crash");
}

// The whole way once, with the real programs: a made-up cube through Blender into a made-up project, then Godot's own import.
async Task Engines()
{
    var settings = new Settings();
    string? godot = OnPath(Environment.GetEnvironmentVariable("GODOT") is { Length: > 0 } g ? g : "godot");
    if (OnPath(Run.Blender(settings)) is null || settings.Tools.Length == 0)
    {
        Console.WriteLine("skipped: Blender (or the repository's tools/ folder) was not found");
        return;
    }

    string project = Dir("engine-game"), raw = Dir("engine-pack");
    File.WriteAllText(Path.Combine(project, "project.godot"), "config_version=5\n\n[application]\nconfig/name=\"Asset Shelf check\"\n");
    string obj = Path.Combine(raw, "cube.obj");
    File.WriteAllText(obj, """
        v 0 0 0
        v 1 0 0
        v 1 1 0
        v 0 1 0
        v 0 0 1
        v 1 0 1
        v 1 1 1
        v 0 1 1
        f 1 2 3 4
        f 5 8 7 6
        f 1 5 6 2
        f 2 6 7 3
        f 3 7 8 4
        f 5 1 4 8
        """);
    settings.GodotProject = project;
    var pack = new Pack { Id = "Check_pack", Title = "Check pack", FilesDir = raw, IndexDir = raw };
    var item = new Item { Pack = pack, Path = "cube.obj", Package = "cube.obj", Name = "cube", Class = "StaticMesh", Kind = "Mesh", Raw = true };
    string blenderDir = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(settings.Tools))!, "blender");
    var (file, written) = await GodotSender.SendAsync(new GroundworkSender.Part(item, [obj], raw, false), "cube", settings, blenderDir);
    byte[] head = new byte[4];
    using (FileStream f = File.OpenRead(file))
    {
        f.ReadExactly(head);
    }

    Check(written && file == Path.Combine(project, "assets", "asset_shelf", "Check_pack", "cube.glb") && Encoding.ASCII.GetString(head) == "glTF", $"Blender made a .glb in the project ({new FileInfo(file).Length:N0} bytes)");
    Check(Directory.GetFileSystemEntries(Path.GetDirectoryName(file)!).SequenceEqual([file]), "and left nothing else beside it");
    if (godot is null)
    {
        Console.WriteLine("skipped: Godot was not found (GODOT, or godot on the PATH)");
        return;
    }

    ProcessStartInfo psi = Run.Capped("3G", false, godot, "--headless", "--import", "--path", project);
    // Godot keeps editor settings and a data folder per project in the user's own folders: for this run they are in the scratch folder
    foreach (string home in new[] { "XDG_DATA_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "APPDATA", "LOCALAPPDATA" })
    {
        psi.Environment[home] = Dir("godot-home");
    }

    psi.RedirectStandardOutput = true;
    psi.RedirectStandardError = true;
    using Process p = Process.Start(psi)!;
    Task<string> err = p.StandardError.ReadToEndAsync(), said = p.StandardOutput.ReadToEndAsync();
    using var patience = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    try
    {
        await p.WaitForExitAsync(patience.Token);
    }
    catch (OperationCanceledException)
    {
        p.Kill(entireProcessTree: true);
        throw new CheckFailed("FAIL Godot's import did not end in 5 minutes");
    }

    string imported = Path.Combine(project, ".godot", "imported");
    string[] scenes = Directory.Exists(imported) ? Directory.GetFiles(imported, "cube.glb-*.scn") : [];
    string log = (await said) + (await err);
    Check(p.ExitCode == 0 && scenes.Length == 1 && File.Exists(file + ".import"),
        $"Godot imported the sent .glb by itself (exit {p.ExitCode}; {(scenes.Length == 1 ? Path.GetFileName(scenes[0]) : "no scene")}){(p.ExitCode == 0 && scenes.Length == 1 ? "" : "\n" + log[Math.Max(0, log.Length - 1500)..])}");
    Check(!log.Split('\n').Any(l => l.Contains("ERROR", StringComparison.Ordinal) && l.Contains("cube", StringComparison.Ordinal)), "without an error about the file");
}

string Dir(string name) => Directory.CreateDirectory(Path.Combine(s, name)).FullName;

static Item Make(Pack p, string path, string cls = "StaticMesh", bool raw = true) =>
    new() { Pack = p, Path = path, Package = path, Name = Path.GetFileNameWithoutExtension(path), Class = cls, Kind = Library.KindOf(cls), Raw = raw };

static string? OnPath(string exe) => Path.IsPathRooted(exe) ? (File.Exists(exe) ? exe : null)
    : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(d => Path.Combine(d, exe)).FirstOrDefault(File.Exists);

static async Task<bool> Runs(ProcessStartInfo psi)
{
    try
    {
        psi.RedirectStandardError = true;
        using Process p = Process.Start(psi)!;
        await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return p.ExitCode == 0;
    }
    catch (System.ComponentModel.Win32Exception)
    {
        return false;
    }
}

static bool Throws<T>(Action act) where T : Exception
{
    try
    {
        act();
        return false;
    }
    catch (T)
    {
        return true;
    }
}

static async Task<bool> ThrowsAsync<T>(Func<Task> act) where T : Exception
{
    try
    {
        await act();
        return false;
    }
    catch (T)
    {
        return true;
    }
}

static void Check(bool ok, string what)
{
    if (!ok)
    {
        throw new CheckFailed("FAIL " + what);
    }

    Console.WriteLine("ok " + what);
}

internal sealed class CheckFailed(string message) : Exception(message);
