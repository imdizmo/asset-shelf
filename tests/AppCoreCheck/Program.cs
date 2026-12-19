// Checks the app's core on a made-up library, with no window, network, Blender, Unreal or Unity:
//   - a library with unreadable index files still loads, and says which packs it could not read
//   - cached exports: one folder per asset (not per name), a new one once the pack is indexed again, a size limit
//   - a Unity send that fails leaves nothing behind and works when tried again; two textures of one name both arrive;
//     a folder that is already there is only called a failed send when it looks like one
//   - tools: both pipes read at once, a time limit that stops the whole tree, a parent that outlives a child killed
//     for memory
//   - Open in Niagara: the tool's answer comes back (starting, or why not), with a stand-in for Unreal's editor
// Run: tests/app-core-check.sh (it gives the scratch folder as the only argument).
using System.Diagnostics;
using System.Text.Json;
using AssetShelf;

// anything unexpected is a plain failure too (an uncaught exception makes the runtime abort and the system store a core dump)
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    Console.WriteLine("FAIL " + e.ExceptionObject);
    Environment.Exit(1);
};
string s = Path.GetFullPath(args.Length > 0 ? args[0] : throw new InvalidOperationException("give a scratch folder"));
Directory.CreateDirectory(s);

// ---- the library -----------------------------------------------------------------------------------------------
string packs = Path.Combine(s, "lib", "packs"), index = Path.Combine(s, "lib", "index");
const string TwoCrates = """
    {"source":"raw","assets":[
     {"path":"red/crate.fbx","package":"red/crate.fbx","name":"crate","class":"StaticMesh","tags":{"Triangles":"12"}},
     {"path":"blue/crate.fbx","package":"blue/crate.fbx","name":"crate","class":"StaticMesh","tags":{"Triangles":"12"}}]}
    """;
void Index(string pack, string? indexJson, string? packJson)
{
    string d = Path.Combine(index, pack);
    Directory.CreateDirectory(d);
    if (indexJson is not null)
    {
        File.WriteAllText(Path.Combine(d, "index.json"), indexJson);
    }

    if (packJson is not null)
    {
        File.WriteAllText(Path.Combine(d, "pack.json"), packJson);
    }
}

Index("Good_1", TwoCrates, """{"title":"Good Crates"}""");
Index("Cut_2", TwoCrates[..(TwoCrates.Length / 2)], """{"title":"Cut Short"}""");       // an index run that was stopped
Index("Empty_3", "", null);                                                              // nothing written yet
Index("Shape_4", """{"source":"raw","assets":{"not":"a list"}}""", null);                // valid JSON, wrong shape
Index("Null_5", """{"assets":[{"path":null,"package":null,"name":null,"class":null,"tags":{}}]}""", null);
Index("Meta_6", TwoCrates, """{"title":"Half a pack.js""");                              // the index is fine, pack.json is not
Index("Later_7", null, """{"title":"Not indexed yet"}""");

Library lib = Library.Load(packs, index);
Pack P(string id) => lib.Packs.Single(p => p.Id == id);
Check(lib.Packs.Count == 7, "every pack is listed, readable or not");
Check(P("Good_1") is { Indexed: true, AssetCount: 2, NotShown: null, Title: "Good Crates" } && lib.Items.Count(i => i.Pack.Id == "Good_1") == 2,
    "the good pack loads beside the broken ones");
foreach (string broken in new[] { "Cut_2", "Empty_3", "Shape_4", "Null_5" })
{
    Check(P(broken) is { Indexed: false, AssetCount: 0, NotShown: "its index could not be read" } && !lib.Items.Any(i => i.Pack.Id == broken),
        $"{broken}: no assets, and under Not shown properly with the reason");
}

Check(P("Cut_2").Title == "Cut Short", "a pack with a broken index keeps its title");
Check(P("Meta_6") is { Indexed: true, AssetCount: 2, NotShown: "its pack.json could not be read" }, "a broken pack.json keeps the pack's assets and is flagged");
Check(P("Later_7") is { Indexed: false, NotShown: "Not indexed" }, "a pack without an index is still just not indexed");
Check(Log.Snapshot().Count(e => e.Area == "library" && e.Text.Contains("not read", StringComparison.Ordinal)) == 5, "each unreadable file is in the log");

// ---- cache folders ---------------------------------------------------------------------------------------------
string cache = Path.Combine(s, "cache");
Item[] crates = [.. lib.Items.Where(i => i.Pack.Id == "Good_1")];
string red = Sender.CacheDir(cache, crates[0]), blue = Sender.CacheDir(cache, crates[1]);
Check(red != blue, "two assets of one pack with the same name get a folder each");
Check(Path.GetDirectoryName(red) == Path.Combine(cache, "Good_1") && Path.GetFileName(red).StartsWith("crate~", StringComparison.Ordinal), "the folder still reads <pack>/<name>…");
Check(red != Path.Combine(cache, "Good_1", "crate") && blue != Path.Combine(cache, "Good_1", "crate"), "a folder of the old <pack>/<name> layout is never reused");
Item Again() => Library.Load(packs, index).Items.First(i => i.Pack.Id == "Good_1" && i.Path == "red/crate.fbx");
Check(Sender.CacheDir(cache, Again()) == red, "reading the library again gives the same folder");
File.SetLastWriteTimeUtc(Path.Combine(index, "Good_1", "index.json"), DateTime.UtcNow.AddMinutes(5));  // indexed again after a sync
Check(Sender.CacheDir(cache, Again()) != red, "a pack that was indexed again gets new folders");
Check(Sender.NamedDir(cache, crates[0]) == Path.Combine(cache, "Good_1", "crate"), "the folder for a Unity project keeps its plain name");

string[] made = [.. new[] { "old", "mid", "new" }.Select((name, n) =>
{
    string d = Path.Combine(cache, "trim", "PackA", name);
    Directory.CreateDirectory(Path.Combine(d, "textures"));
    File.WriteAllBytes(Path.Combine(d, "textures", "t.png"), new byte[4000]);
    Directory.SetLastWriteTimeUtc(d, DateTime.UtcNow.AddHours(n - 5));
    return d;
})];
Sender.TrimCache(Path.Combine(cache, "trim"), made[0], 9000);
Check(Directory.Exists(made[0]) && !Directory.Exists(made[1]) && Directory.Exists(made[2]), "over its limit the cache drops the oldest folder, except the one just made");
Sender.TrimCache(Path.Combine(cache, "trim"), made[2], 9000);
Check(Directory.Exists(made[0]) && Directory.Exists(made[2]), "under its limit nothing is dropped");

// ---- the Unity send --------------------------------------------------------------------------------------------
string unity = Path.Combine(s, "unity"), src = Path.Combine(s, "src");
Directory.CreateDirectory(Path.Combine(unity, "Assets"));
Directory.CreateDirectory(Path.Combine(src, "a"));
Directory.CreateDirectory(Path.Combine(src, "b"));
File.WriteAllText(Path.Combine(src, "a", "wood.png"), "picture A");
File.WriteAllText(Path.Combine(src, "b", "wood.png"), "picture B");
string model = Path.Combine(src, "crate.fbx");
string dest = UnitySender.Destination(crates[0], new Settings { UnityProject = unity });
Check(dest == Path.Combine(unity, "Assets", "AssetShelf", "Good_1", "crate"), "the place in the Unity project is unchanged");
using JsonDocument prepared = JsonDocument.Parse(JsonSerializer.Serialize(new
{
    materials = new object[]
    {
        new { name = "Side", @base = Path.Combine(src, "a", "wood.png") },
        new { name = "Top", @base = Path.Combine(src, "b", "wood.png") },
        new { name = "Side", @base = Path.Combine(src, "a", "wood.png") },  // a second material of the same name
    },
}));
string[] roots = [src + Path.DirectorySeparatorChar];
try
{
    UnitySender.Place(prepared.RootElement, [model], dest, roots, "urp", false, "crate");  // the model is not there: fails at the last step
    Check(false, "a send with a missing model fails");
}
catch (FileNotFoundException)
{
    Check(!Directory.EnumerateFileSystemEntries(Path.Combine(unity, "Assets")).Any(), "a failed send leaves nothing in the Unity project");
}

File.WriteAllText(model, "mesh");
var (textures, materials) = UnitySender.Place(prepared.RootElement, [model], dest, roots, "urp", false, "crate");
Check(textures == 2 && materials == 3 && File.Exists(Path.Combine(dest, "crate.fbx")) && File.Exists(Path.Combine(dest, "crate.fbx.meta")), "trying again sends it");
Check(Directory.GetDirectories(Path.GetDirectoryName(dest)!).Length == 1, "nothing but the asset's folder is left beside it");
string GuidOf(string meta) => File.ReadAllLines(meta).First(l => l.StartsWith("guid: ", StringComparison.Ordinal))["guid: ".Length..];
string Tex(string name) => Path.Combine(dest, "Textures", name);
Check(File.ReadAllText(Tex("wood.png")) == "picture A" && File.ReadAllText(Tex("wood_2.png")) == "picture B", "two textures with the same file name both arrive");
string Mat(string name) => File.ReadAllText(Path.Combine(dest, "Materials", name));
Check(Mat("Side.mat").Contains(GuidOf(Tex("wood.png.meta")), StringComparison.Ordinal) && Mat("Top.mat").Contains(GuidOf(Tex("wood_2.png.meta")), StringComparison.Ordinal),
    "each material points at its own texture");
Check(Mat("Side_2.mat").Contains(GuidOf(Tex("wood.png.meta")), StringComparison.Ordinal) && File.ReadAllText(Path.Combine(dest, "crate.fbx.meta")).Contains(GuidOf(Path.Combine(dest, "Materials", "Side_2.mat.meta")), StringComparison.Ordinal),
    "two materials of one name are both kept, and the model knows both");
try
{
    UnitySender.Place(prepared.RootElement, [model], dest, roots, "urp", false, "crate");
    Check(false, "a folder that is already there is not replaced");
}
catch (IOException)
{
    Check(File.ReadAllText(Tex("wood.png")) == "picture A" && Directory.GetDirectories(Path.GetDirectoryName(dest)!).Length == 1, "a folder that is already there is left as it is");
}

// a folder that is already there: only one that looks like a failed send gets the advice to delete it. With the
// pack's own folders an asset's folder can hold another finished asset, and that one must never be called a leftover.
// (No files are given, so a send that wrongly went ahead would stop before it starts Blender.)
var mirror = new Settings { UnityProject = unity, UnityMirrorPack = true };
Task<string> Send(Item item, Settings to) => UnitySender.SendAsync(item, [], null, false, to, src);
string nest = UnitySender.Destination(crates[0], mirror), lid = Path.Combine(nest, "lid", "lid.fbx");
Check(nest == Path.Combine(unity, "Assets", "AssetShelf", "Good_1", "red", "crate"), "with the pack's own folders the asset goes under its folder in the pack");
Directory.CreateDirectory(Path.Combine(nest, "lid", "Textures"));
File.WriteAllText(lid, "mesh");
string line = await Send(crates[0], mirror);
Check(line.Contains("left as it is", StringComparison.Ordinal) && !line.Contains("delete", StringComparison.Ordinal) && !line.Contains("failed", StringComparison.Ordinal) && File.Exists(lid),
    $"a folder that holds another asset is left alone, with no advice to delete it (said: {line})");
string half = UnitySender.Destination(crates[1], mirror);
Directory.CreateDirectory(Path.Combine(half, "Materials"));
Directory.CreateDirectory(Path.Combine(half, "Textures"));
File.WriteAllText(Path.Combine(half, "Textures", "wood.png"), "picture A");
File.WriteAllText(Path.Combine(half, "Textures.meta"), "folderAsset: yes");  // Unity saw the folder
line = await Send(crates[1], mirror);
Check(line.Contains("an earlier send that failed?", StringComparison.Ordinal) && line.Contains("left as it is", StringComparison.Ordinal) && Directory.Exists(Path.Combine(half, "Textures")),
    $"what a failed send of an earlier version left is called that, and kept (said: {line})");
File.WriteAllText(Path.Combine(half, "notes.txt"), "mine");
line = await Send(crates[1], mirror);
Check(!line.Contains("delete", StringComparison.Ordinal) && line.Contains("left as it is", StringComparison.Ordinal), "with anything else in it the folder is not called a failed send");
line = await Send(crates[0], new Settings { UnityProject = unity });
Check(line.Contains("already in Unity", StringComparison.Ordinal), "an asset that is in the project says so");
Directory.Delete(half, recursive: true);
Directory.CreateDirectory(half);
line = await Send(crates[1], mirror);
Check(!line.Contains("left as it is", StringComparison.Ordinal), "an empty folder does not stand in the way of a send");

// ---- running tools ---------------------------------------------------------------------------------------------
if (OperatingSystem.IsWindows() || !OnPath("bash"))
{
    Console.WriteLine("skip the checks that start a tool: they are written for bash");
    Console.WriteLine("all passed");
    return;
}

// 1 MB on each pipe, the second one first: reading one pipe to its end before the other stopped here for ever
Task<(int Exit, string Out, string Err)> chatty = Run.ToEndAsync(Bash("head -c 1000000 /dev/zero | tr '\\0' o; head -c 1000000 /dev/zero | tr '\\0' e >&2; echo end; exit 7"), TimeSpan.FromSeconds(30), "chatty");
Check(await Task.WhenAny(chatty, Task.Delay(20000)) == chatty, "a tool that fills both pipes ends");
var said = await chatty;
Check(said.Exit == 7 && said.Out.EndsWith("end\n", StringComparison.Ordinal) && said.Err.EndsWith('e') && said.Out.Length < 100_000 && said.Err.Length < 100_000,
    "its exit code and the end of both pipes come back, not all of what it printed");

string pidFile = Path.Combine(s, "child.pid");
var clock = Stopwatch.StartNew();
try
{
    await Run.ToEndAsync(Bash($"sleep 300 & echo $! > '{pidFile}'; wait"), TimeSpan.FromSeconds(1), "stuck");
    Check(false, "a tool that does not end is stopped");
}
catch (InvalidOperationException e)
{
    Check(clock.Elapsed < TimeSpan.FromSeconds(15) && e.Message.Contains("not finished after 1 s", StringComparison.Ordinal), "a tool that does not end is stopped at its time limit");
    int child = int.Parse(File.ReadAllText(pidFile).Trim());
    for (int i = 0; i < 50 && Alive(child); i++)
    {
        await Task.Delay(100);
    }

    Check(!Alive(child), "and so is what it had started");
}

// a parent (the indexer) whose child (Blender) outgrows the cap: the child is killed, the parent goes on.
// The child stops by itself at 256 MB, so on a system where the cap does not apply it cannot run away.
const string Hungry = "python3 -I -c 'b = [b\"x\" * (8 << 20) for _ in range(32)]'; echo child=$?; sleep 2; echo survived";
ProcessStartInfo capped = Run.Capped("64M", false, "bash", "-c", Hungry);
if (!OnPath("python3") || capped.FileName != "systemd-run" || await Quiet("systemd-run", "--user", "--scope", "-q", "true") != 0)
{
    Console.WriteLine("skip a parent outlives a child killed for memory: needs python3 and a systemd user session");
}
else if (await SystemdVersion() < 253)
{
    Console.WriteLine("skip a parent outlives a child killed for memory: this systemd is older than 253, a scope has no OOMPolicy there");
}
else
{
    var oom = await Run.ToEndAsync(capped, TimeSpan.FromSeconds(60), "memory cap");
    if (oom.Out.Contains("child=0", StringComparison.Ordinal))
    {
        Console.WriteLine("skip a parent outlives a child killed for memory: the memory cap does not apply on this system");
    }
    else
    {
        Check(oom.Out.Contains("child=137", StringComparison.Ordinal) && oom.Out.Contains("survived", StringComparison.Ordinal), $"a parent outlives a child killed for memory (said: {oom.Out.Trim().ReplaceLineEndings(", ")})");
    }
}

// ---- open an effect in Unreal -----------------------------------------------------------------------------------
// the real tools/export_fbx.py --open, a stand-in for the editor (it ends at once) and a home folder of its own, so
// the project it fills is not the user's ~/.cache/asset-shelf/open-host
string open = Path.Combine(s, "open"), fxPacks = Path.Combine(open, "packs"), fxIndex = Path.Combine(open, "index");
string standIn = Path.Combine(open, "engine", "Engine", "Binaries", "Linux", "UnrealEditor");
Directory.CreateDirectory(Path.GetDirectoryName(standIn)!);
File.WriteAllText(standIn, "#!/bin/sh\nexit 0\n");
File.SetUnixFileMode(standIn, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
Directory.CreateDirectory(Path.Combine(fxIndex, "Fx_1"));
File.WriteAllText(Path.Combine(fxIndex, "Fx_1", "index.json"), """
    {"assets":[
     {"path":"/Game/FX/NS_Fire.NS_Fire","package":"/Game/FX/NS_Fire","name":"NS_Fire","class":"NiagaraSystem","tags":{}},
     {"path":"/Game/FX/NS_Gone.NS_Gone","package":"/Game/FX/NS_Gone","name":"NS_Gone","class":"NiagaraSystem","tags":{}}]}
    """);
Directory.CreateDirectory(Path.Combine(fxPacks, "Fx_1", "unreal", "Content", "FX"));
File.WriteAllText(Path.Combine(fxPacks, "Fx_1", "unreal", "Content", "FX", "NS_Fire.uasset"), "x");
Library fx = Library.Load(fxPacks, fxIndex);
Item Effect(string name) => fx.Items.Single(i => i.Name == name);
Check(Effect("NS_Fire") is { Kind: "VFX", Raw: false }, "a Niagara system is an effect (the Open in Niagara button is for those)");
string? home = Environment.GetEnvironmentVariable("HOME"), outbox = Environment.GetEnvironmentVariable("ASSET_SHELF_OUTBOX");
Environment.SetEnvironmentVariable("HOME", Path.Combine(open, "home"));
Environment.SetEnvironmentVariable("ASSET_SHELF_OUTBOX", Path.Combine(open, "outbox"));
Task<string> Engine() => Task.FromResult(Path.Combine(open, "engine"));
try
{
    try
    {
        await Sender.OpenInUnrealAsync(Effect("NS_Gone"), new Settings(), Engine);
        Check(false, "an effect whose files are not in the pack is not opened");
    }
    catch (InvalidOperationException e)
    {
        Check(e.Message.StartsWith("none of its files are in ", StringComparison.Ordinal), $"an effect whose files are not in the pack: the tool's reason is passed on (said: {e.Message})");
    }

    await Task.Delay(500);  // the tool that just answered gives the project back as it ends
    await Sender.OpenInUnrealAsync(Effect("NS_Fire"), new Settings(), Engine);
    Check(File.Exists(Path.Combine(open, "home", ".cache", "asset-shelf", "open-host", "Content", "FX", "NS_Fire.uasset")), "an effect is copied into the project made for it, and the app goes on once the editor is starting");
    Check(Directory.GetFiles(Path.Combine(open, "open"), "*.json").Length == 0, "the job files are cleared away");
}
finally
{
    Environment.SetEnvironmentVariable("HOME", home);
    Environment.SetEnvironmentVariable("ASSET_SHELF_OUTBOX", outbox);
}

Console.WriteLine("all passed");

static ProcessStartInfo Bash(string script) => new("bash") { ArgumentList = { "-c", script } };

static bool Alive(int pid) => Directory.Exists($"/proc/{pid}") && !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ", StringComparison.Ordinal);

static bool OnPath(string exe) =>
    (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(d => d.Length > 0 && File.Exists(Path.Combine(d, exe)));

// "systemd 255 (255.4-1)" -> 255; read here on its own, so the check does not lean on the code it checks
static async Task<int> SystemdVersion()
{
    string[] words = (await Run.ToEndAsync(new ProcessStartInfo("systemd-run", "--version"), TimeSpan.FromSeconds(20), "systemd-run")).Out.Split(' ', '\n');
    return words.Length > 1 && int.TryParse(words[1].Split('.', '~', '-')[0], out int v) ? v : 0;
}

static async Task<int> Quiet(string exe, params string[] a)
{
    var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (string x in a)
    {
        psi.ArgumentList.Add(x);
    }

    try
    {
        return (await Run.ToEndAsync(psi, TimeSpan.FromSeconds(20), exe)).Exit;
    }
    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
    {
        return -1;
    }
}

static void Check(bool ok, string what)
{
    if (!ok)
    {
        // a plain exit: an exception nobody catches makes the runtime abort, and the system then stores a core dump
        Console.WriteLine("FAIL " + what);
        Environment.Exit(1);
    }

    Console.WriteLine("ok " + what);
}
