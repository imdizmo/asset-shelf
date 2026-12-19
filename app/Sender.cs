using System.Diagnostics;
using System.Text.Json;

namespace AssetShelf;

/// <summary>Brings assets into an Unreal project (file copies) or hands them to Blender (a job file its add-on picks up).</summary>
public static class Sender
{
    private static readonly string[] PackageExtensions = [".uasset", ".umap", ".uexp", ".ubulk", ".uptnl"];

    /// <summary>The files on disk of an Unreal package, /Game/A/B -> &lt;pack&gt;/unreal/Content/A/B.*</summary>
    public static IEnumerable<string> PackageFiles(Item item)
    {
        string rel = item.Package.StartsWith("/Game/", StringComparison.Ordinal) ? item.Package["/Game/".Length..] : item.Package.TrimStart('/');
        string stem = Path.Combine(item.Pack.FilesDir, "unreal", "Content", rel);
        return PackageExtensions.Select(e => stem + e).Where(File.Exists);
    }

    /// <summary>What sending would do: the files to copy, the packages already in the project, those missing from the pack.</summary>
    public sealed record UnrealPlan(List<(string Src, string Dst, long Size)> Copy, List<string> Already, List<string> Missing)
    {
        public long Bytes => Copy.Sum(c => c.Size);
    }

    /// <summary>Works out a send without copying anything: per package, its files that are not yet in &lt;project&gt;/Content.</summary>
    public static UnrealPlan PlanUnreal(IEnumerable<Item> items, string projectDir)
    {
        var plan = new UnrealPlan([], [], []);
        string content = Path.Combine(projectDir, "Content");
        foreach (Item item in items.Where(i => !i.Raw).DistinctBy(i => i.Package))
        {
            string src = Path.Combine(item.Pack.FilesDir, "unreal", "Content");
            List<string> files = PackageFiles(item).ToList();
            if (files.Count == 0)
            {
                plan.Missing.Add(item.Package);
                continue;
            }

            var todo = files.Select(f => (f, Path.Combine(content, Path.GetRelativePath(src, f)))).Where(x => !File.Exists(x.Item2)).ToList();
            if (todo.Count == 0)
            {
                plan.Already.Add(item.Package);
            }

            plan.Copy.AddRange(todo.Select(x => (x.f, x.Item2, new FileInfo(x.f).Length)));
        }

        return plan;
    }

    /// <summary>
    /// Copies the planned files into &lt;project&gt;/Content at the same paths, so their references hold. A file that has
    /// appeared since the plan is left alone (never overwritten). Returns how many were copied.
    /// </summary>
    public static int ToUnreal(UnrealPlan plan, IProgress<double>? progress = null)
    {
        int copied = 0;
        // progress by bytes: one big texture weighs more than many small materials
        long total = Math.Max(1, plan.Bytes), done = 0;
        foreach (var (src, dst, size) in plan.Copy)
        {
            if (!File.Exists(dst))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(src, dst + ".part", overwrite: true);
                File.Move(dst + ".part", dst);
                copied++;
            }

            done += size;
            progress?.Report((double)done / total);
        }

        return copied;
    }

    /// <summary>The packages already in an Unreal project (/Game/... names from &lt;project&gt;/Content).</summary>
    public static HashSet<string> ProjectPackages(string projectDir)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string content = Path.Combine(projectDir, "Content");
        if (!Directory.Exists(content))
        {
            return set;
        }

        foreach (string f in Directory.EnumerateFiles(content, "*.*", SearchOption.AllDirectories))
        {
            if (f.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".umap", StringComparison.OrdinalIgnoreCase))
            {
                string rel = Path.GetRelativePath(content, f).Replace('\\', '/');
                set.Add("/Game/" + rel[..rel.LastIndexOf('.')]);
            }
        }

        return set;
    }

    /// <summary>The export cache holds at most this much (tools/export_fbx.py's CACHE_MAX is the same); the exports
    /// used longest ago go first.</summary>
    public const long ExportCacheMax = 5L << 30;

    /// <summary>A name from a third-party file reduced to safe file-name characters.</summary>
    private static string Safe(string s)
    {
        string t = System.Text.RegularExpressions.Regex.Replace(s, @"[^A-Za-z0-9_.-]", "_").Trim('.');
        return t.Length == 0 ? "_" : t.Length > 120 ? t[..120] : t;
    }

    private static string Under(string root, Item item, string name)
    {
        string dir = Path.GetFullPath(Path.Combine(root, Safe(item.Pack.Id), name));
        string full = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        return dir.StartsWith(full, StringComparison.Ordinal) ? dir : throw new InvalidOperationException("unsafe asset name: " + item.Name);
    }

    /// <summary>A folder a person reads, root/&lt;pack&gt;/&lt;name&gt; (what a Unity project gets): both parts reduced to safe
    /// file-name characters, checked to stay under root. Two assets of a pack with one name share it: for a cache
    /// use <see cref="CacheDir"/>.</summary>
    public static string NamedDir(string root, Item item) => Under(root, item, Safe(item.Name));

    /// <summary>A cache folder for one asset: root/&lt;pack&gt;/&lt;name&gt;~&lt;key&gt;. The key is made of the asset's full path in
    /// its pack, so two assets with one name never share a folder (the second used to get the first one's model),
    /// and of the pack's <see cref="Pack.Stamp"/>, so nothing made before the pack was updated is taken for current.
    /// The '~' is a character the readable part never holds: a folder of the older root/&lt;pack&gt;/&lt;name&gt; layout
    /// cannot be mistaken for one of these.</summary>
    public static string CacheDir(string root, Item item)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{item.Pack.Id}\n{item.Path}\n{item.Pack.Stamp}"));
        return Under(root, item, Safe(item.Name) + "~" + Convert.ToHexString(hash, 0, 6).ToLowerInvariant());
    }

    /// <summary>Keeps a cache of asset folders (root/&lt;pack&gt;/&lt;asset&gt;) to <paramref name="max"/> bytes: the folders used
    /// longest ago are deleted first, never <paramref name="keep"/>. A cache that cannot be trimmed is only logged.</summary>
    public static void TrimCache(string root, string keep, long max)
    {
        try
        {
            // a link in the cache is never walked into: what it points at is not ours to delete
            var dirs = new DirectoryInfo(root).EnumerateDirectories().Where(d => d.LinkTarget is null)
                .SelectMany(d => d.EnumerateDirectories()).Where(d => d.LinkTarget is null)
                .Select(d => (Dir: d, Size: d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)))
                .OrderBy(d => d.Dir.LastWriteTimeUtc).ToList();
            long total = dirs.Sum(d => d.Size);
            foreach (var (dir, size) in dirs)
            {
                if (total <= max)
                {
                    break;
                }

                if (dir.FullName != Path.GetFullPath(keep))
                {
                    dir.Delete(recursive: true);
                    total -= size;
                    Log.Write("cache", $"dropped {dir.Parent!.Name}/{dir.Name} ({size >> 20} MB): over {max >> 20} MB");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("cache", $"{root} not trimmed ({e.Message})");
        }
    }

    /// <summary>The folder the Blender add-on watches (ASSET_SHELF_OUTBOX, or ~/.cache/asset-shelf/outbox).</summary>
    public static string Outbox() =>
        Environment.GetEnvironmentVariable("ASSET_SHELF_OUTBOX") is { Length: > 0 } o ? o
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "asset-shelf", "outbox");

    /// <summary>Drops a job for Blender: the files to import and where to look for loose textures.</summary>
    public static void ToBlender(string name, IReadOnlyList<string> files, string? textureDir, bool unreal = false, string? provenance = null)
    {
        string box = Outbox();
        Directory.CreateDirectory(box);
        string job = Path.Combine(box, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.json");
        File.WriteAllText(job + ".part", JsonSerializer.Serialize(new { name, files, textures = textureDir, unreal, provenance }));
        File.Move(job + ".part", job);
    }

    /// <summary>Exports an Unreal asset with its textures: ShelfIndex reads the editor packages itself (static meshes, to
    /// .glb, in a second or two); anything it does not handle goes through Unreal's headless editor (FBX), and only
    /// then is <paramref name="engine"/> asked for (it may install Unreal).</summary>
    /// <returns>The export folder and the model files in it.</returns>
    public static async Task<(string Dir, List<string> Fbx)> ExportAsync(Item item, Settings settings, Func<Task<string>> engine)
    {
        string exports = Path.Combine(Path.GetDirectoryName(Outbox())!, "exports");
        string outDir = CacheDir(exports, item);
        List<string> Models() => Directory.Exists(outDir)
            ? Directory.GetFiles(outDir).Where(f => f.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase)).ToList()
            : [];
        if (File.Exists(Path.Combine(outDir, ".done")) && Models() is { Count: > 0 } done)
        {
            Directory.SetLastWriteTime(outDir, DateTime.Now);
            return (outDir, done);
        }

        // the asset and every package it needs: only these are copied out of the pack, so a handful of files is read
        List<Item> needs = Library.Needs(item);
        string jobFile = outDir + ".job.json";
        Directory.CreateDirectory(Path.GetDirectoryName(jobFile)!);
        await File.WriteAllTextAsync(jobFile, JsonSerializer.Serialize(new
        {
            pack = Path.Combine(item.Pack.FilesDir, "unreal"),
            asset = item.Path,
            @class = item.Class,
            @out = outDir,
            packages = needs.Select(i => i.Package).Prepend(item.Package).ToList(),
            textures = needs.Where(i => i.Class == "Texture2D").Select(i => i.Path).ToList(),
        })).ConfigureAwait(false);
        if (Run.ShelfIndex(settings) is { } shelfIndex)
        {
            using var quick = Log.Time("export", $"{item.Name}: without Unreal");
            var (exit, said) = await RunLogged(Run.Capped("4G", false, shelfIndex, "export", "--job", jobFile), () => quick.Ms).ConfigureAwait(false);
            if (exit == 0 && Models() is { Count: > 0 } models)
            {
                File.Delete(jobFile);
                TrimCache(exports, outDir, ExportCacheMax);  // export_fbx.py trims after its own exports, nothing did after these
                return (outDir, models);
            }

            Log.Write("export", exit == 3 ? $"{item.Class}: through Unreal" : $"without Unreal failed ({exit}): {said.Trim()}; through Unreal");
        }

        string unreal = await engine().ConfigureAwait(false);
        var psi = new ProcessStartInfo(Run.Python(settings))
        {
            ArgumentList = { "-I", "-u", Path.Combine(settings.Tools, "export_fbx.py"), "--engine", unreal, "--job", jobFile },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var step = Log.Time("export", $"{item.Name}: {needs.Count + 1} packages from {item.Pack.Id}");
        Log.Write("export", $"{item.Name} ({item.Class}) start");
        using Process p = new() { StartInfo = psi };
        var output = new System.Text.StringBuilder();
        void Line(object? _, DataReceivedEventArgs e)
        {
            if (e.Data is { Length: > 0 } l)
            {
                lock (output)
                {
                    output.AppendLine(l);
                }

                Log.Write("export", l.Length > 2000 ? l[..2000] + "…" : l, step.Ms);
            }
        }

        p.OutputDataReceived += Line;
        p.ErrorDataReceived += Line;
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync().ConfigureAwait(false);
        string log = output.ToString();
        File.Delete(jobFile);
        List<string> fbx = Models();
        if (p.ExitCode != 0 || fbx.Count == 0)
        {
            throw new InvalidOperationException("export failed: " + log[Math.Max(0, log.Length - 400)..]);
        }

        return (outDir, fbx);
    }

    /// <summary>Runs a tool, logging each line it prints; its exit code and its last lines.</summary>
    private static async Task<(int Exit, string Output)> RunLogged(ProcessStartInfo psi, Func<double> ms)
    {
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        using Process p = new() { StartInfo = psi };
        var tail = new Queue<string>();
        void Line(object? _, DataReceivedEventArgs e)
        {
            if (e.Data is { Length: > 0 } l)
            {
                lock (tail)
                {
                    tail.Enqueue(l);
                    if (tail.Count > 8) tail.Dequeue();
                }

                Log.Write("export", l.Length > 2000 ? l[..2000] + "…" : l, ms());
            }
        }

        p.OutputDataReceived += Line;
        p.ErrorDataReceived += Line;
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync().ConfigureAwait(false);
        lock (tail)
        {
            return (p.ExitCode, string.Join('\n', tail));
        }
    }

    /// <summary>Opens an Unreal asset in Unreal's own editor for it (Niagara for an effect): tools/export_fbx.py --open
    /// copies the asset and what it needs into a small project of its own and starts the editor there, which stays
    /// until the user closes it. Returns once the editor is starting.</summary>
    public static async Task OpenInUnrealAsync(Item item, Settings settings, Func<Task<string>> engine)
    {
        string unreal = await engine().ConfigureAwait(false);
        string jobFile = Path.Combine(Path.GetDirectoryName(Outbox())!, "open", $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.unreal.json");
        Directory.CreateDirectory(Path.GetDirectoryName(jobFile)!);
        await File.WriteAllTextAsync(jobFile, JsonSerializer.Serialize(new
        {
            pack = Path.Combine(item.Pack.FilesDir, "unreal"),
            asset = item.Path,
            packages = Library.Needs(item).Select(i => i.Package).Prepend(item.Package).ToList(),
        })).ConfigureAwait(false);
        // not disposed, not waited for: the tool runs on for as long as the editor's window is open
        Process p = Process.Start(new ProcessStartInfo(Run.Python(settings))
        {
            ArgumentList = { "-I", "-u", Path.Combine(settings.Tools, "export_fbx.py"), "--engine", unreal, "--job", jobFile, "--open" },
            RedirectStandardOutput = true,
        })!;
        const string Mark = "ASSETSHELF OPEN ", Failed = Mark + "failed: ";
        string? line;
        do
        {
            line = await p.StandardOutput.ReadLineAsync().ConfigureAwait(false);
        }
        while (line is not null && !line.StartsWith(Mark, StringComparison.Ordinal));
        File.Delete(jobFile);
        Log.Write("unreal", $"open {item.Name} ({item.Class}): {line ?? "the tool ended without an answer"}");
        if (line is null || line.StartsWith(Failed, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(line?[Failed.Length..] ?? "Unreal could not be started (see the log, Ctrl+Shift+L)");
        }
    }

    /// <summary>Exports an Unreal asset to FBX and hands it to the open Blender.</summary>
    public static async Task<string> UnrealToBlenderAsync(Item item, Settings settings, Func<Task<string>> engine, string? provenance = null)
    {
        var (dir, fbx) = await ExportAsync(item, settings, engine).ConfigureAwait(false);
        ToBlender(item.Name, fbx, dir, unreal: true, provenance: provenance);
        return dir;
    }

    /// <summary>
    /// Starts a new Blender window holding only these files (blender/open_in_blender.py imports them into an empty
    /// scene). Blender runs as its own user service with a memory cap, so it outlives the app.
    /// </summary>
    public static void OpenInBlender(string name, IReadOnlyList<string> files, string? textureDir, string blenderDir, Settings settings, bool unreal = false)
    {
        string box = Path.Combine(Path.GetDirectoryName(Outbox())!, "open");
        Directory.CreateDirectory(box);
        string job = Path.Combine(box, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.json");
        File.WriteAllText(job, JsonSerializer.Serialize(new { name, files, textures = textureDir, unreal }));
        ProcessStartInfo psi = Run.Capped("16G", true, Run.Blender(settings), "--disable-autoexec", "--python", Path.Combine(blenderDir, "open_in_blender.py"), "--", job);
        using Process? p = Process.Start(psi);
        Log.Write("blender", $"new window for {name}: {files.Count} file(s), job {Path.GetFileName(job)}");
    }
}
