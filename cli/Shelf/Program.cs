// shelf: Asset Shelf from the command line. Searches the library the app shows (its settings, or the team library when
// a team server is set), shows a pack or an asset, and pulls an asset into a project with its provenance and licence.
// Made for scripts and coding agents; skills/asset-shelf/SKILL.md tells an agent how to use it.
using System.Text.Json;

namespace AssetShelf;

public static class Cli
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task<int> Main(string[] args)
    {
        try
        {
            return args switch
            {
                ["search", .. var rest] => await Search(rest),
                ["views", .. var rest] => await Views(rest),
                ["packs", .. var rest] => await Packs(rest),
                ["find", .. var rest] => await Find(rest),
                ["show", var id, .. var rest] => await Show(id, rest),
                ["pull", .. var rest] => await PullAll(rest),
                ["install-skill"] => InstallSkill(),
                ["prep", var id, .. var rest] => await Prep(id, rest),
                ["licences", .. var rest] => await Licences.Run(rest),
                ["mcp"] => await Mcp.Run(),
                _ => Usage(),
            };
        }
        catch (InvalidOperationException e)
        {
            Console.Error.WriteLine($"shelf: {e.Message}");
            return 1;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("""
            usage:
              shelf search <words...> [--kind Mesh,Character,...] [--pack <words>] [--licence <words>] [--limit 20] [--json]
              shelf search ... [--view icons|interface|logic|characters|animations|weapons|buildings|props|nature|effects|materials|sounds]
                               [--feature <words>] [--action <words>] [--skeleton <words>]   (logic by game feature; clips by what they are for)
                               [--project <name>] [--fit Good,Maybe] [--hide pixel,scifi] [--exact]
              shelf views [--json]           (the views, game features and clip actions, with how many assets each holds)
              shelf find <what you need> [--project <name>] [--json]
                               one answer: what the project already has, then the best packs and assets for it
              shelf packs [<words...>] [--type <words>] [--system <words>] [--project <name>] [--fit Good,Maybe] [--limit 40] [--json]
              shelf show <pack id | asset id> [--json]
              shelf pull <asset id> [<asset id>...] --to <folder> [--format model|unreal|raw] [--force] [--json]
              shelf search <words...> --sound short,loud,low,unpitched,dark,loops,mono,...   (measured sounds; any word of a kind, all kinds)
              shelf search --meaning "<description>" | --like <asset id> [--kind ...] [--pack ...] [--limit 20] [--json]
                                             (needs the shelf-meaning add-on, installed on its own)
              shelf prep <asset id> --to <folder> [--check] [--fix] [--max-tris N] [--lods 0-4] [--collision]
                         [--target unreal|godot|groundwork|blender] [--json]   (needs Blender; the asset is only read)
              shelf install-skill            (puts the asset-shelf skill in ~/.claude/skills)
              shelf licences --project <folder> [--out <file>] [--json]
                                             (the project's third-party licences file, in Markdown: every pack sent or pulled into it)
              shelf mcp                      (a Model Context Protocol server on stdin/stdout: the commands above as tools for an AI agent)
            An asset id is <pack id>/<asset path>, as search prints it. Kinds: Mesh, Character, Animation, VFX, Sound,
            Blueprint, Map, Material, Texture, Other.
            """);
        return 2;
    }

    // ---- the library, as the app sees it ----

    private static Settings? _settings => Shelves.Settings;

    private static Library? _loaded;

    // one load per run: several pulls in one call share it
    private static async Task<Library> LoadAsync() => _loaded ??= await Shelves.LoadAsync();

    /// <summary>`shelf pull <id> [<id>...]`: every id before the first option, one library load for all; a failed one is
    /// reported and the rest go on.</summary>
    private static async Task<int> PullAll(string[] args)
    {
        string[] ids = [.. args.TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal))];
        string[] rest = args[ids.Length..];
        if (ids.Length == 0)
        {
            return Usage();
        }

        int failed = 0;
        foreach (string id in ids)
        {
            try
            {
                await Pull(id, rest);
            }
            catch (InvalidOperationException e) when (ids.Length > 1)
            {
                Console.Error.WriteLine($"{T(id)}: {e.Message}");
                failed++;
            }
        }

        return failed == 0 ? 0 : 1;
    }

    private static string LibraryRoot => Shelves.LibraryRoot;

    private static string Id(Item i) => Shelves.Id(i);

    private static Item? FindItem(Library lib, string id) => Shelves.Find(lib, id);

    private static string? Option(string[] args, string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

    private static string[] Words(string? s) => s is null ? [] : [.. Library.Words(s).Select(w => w.ToLowerInvariant())];

    // ---- search ----

    private static async Task<int> Search(string[] args)
    {
        if (Option(args, "--meaning") is not null || Option(args, "--like") is not null)
        {
            return await SearchByMeaning(args);
        }

        var free = args.Where((a, i) => !a.StartsWith("--", StringComparison.Ordinal) && (i == 0 || !ValueFlags.Contains(args[i - 1]))).ToList();
        string[] query = Words(string.Join(' ', free));
        // a word also finds the other words of its group (pickaxe: mining, dig...), unless --exact
        string[][] wide = [.. query.Select(w => args.Contains("--exact") ? [w] : Sorting.Expand(w))];
        string? view = Option(args, "--view")?.ToLowerInvariant();
        if (view is not null && Sorting.Views.All(v => v.Key != view))
        {
            throw new InvalidOperationException($"--view takes {string.Join(", ", Sorting.Views.Select(v => v.Key))} (not {view}).");
        }

        string[] feature = Words(Option(args, "--feature")), action = Words(Option(args, "--action")), skeleton = Words(Option(args, "--skeleton"));
        var (project, fits) = ProjectOf(args);
        HashSet<string>? kinds = Option(args, "--kind") is { } k ? new(k.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase) : null;
        string[] pack = Words(Option(args, "--pack")), licence = Words(Option(args, "--licence"));
        int limit = int.TryParse(Option(args, "--limit"), out int l) ? Math.Clamp(l, 1, 500) : 20;
        HashSet<string> sound = [.. (Option(args, "--sound") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
        if (sound.FirstOrDefault(w => SoundFacts.Words.All(x => x.Key != w)) is { } unknown)
        {
            throw new InvalidOperationException($"--sound takes {string.Join(", ", SoundFacts.Words.Select(w => w.Key))} (not {unknown}).");
        }

        Library lib = await LoadAsync();
        var hits = lib.Items
            .Where(i => i.Published is null && (kinds is null ? view is not null || feature.Length + action.Length + skeleton.Length > 0 || Library.DefaultKinds.Contains(i.Kind) : kinds.Contains(i.Kind)))
            .Where(i => view is null || i.Views.Contains(view))
            .Where(i => feature.All(w => i.Features.Any(f => f.Contains(w, StringComparison.OrdinalIgnoreCase))))
            .Where(i => action.All(w => i.Action.Contains(w, StringComparison.OrdinalIgnoreCase)) && skeleton.All(w => i.Skeleton.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Where(i => !project.Hides(i) && (fits is null || fits.Contains(project.FitOf(i.Pack))))
            .Where(i => Sorting.Matches(i.SearchText, wide))
            .Where(i => pack.All(w => (i.Pack.Title + " " + i.Pack.Id).Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Where(i => licence.All(w => LicenceOf(i.Pack).Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Where(i => SoundFacts.Fits(i.Sound, sound))
            .Select(i => (Item: i, Score: Sorting.Score(i, query, wide) + project.Bonus(i.Pack)))
            .OrderByDescending(h => h.Score).ThenBy(h => h.Item.Name, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(h => Sorting.VariantKey(h.Item))  // Rock_LOD0, Rock_LOD1, Rock_02: one row
            .Take(limit).Select(h => h.Item).ToList();

        if (args.Contains("--json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(hits.Select(i => new { id = Id(i), name = i.Name, kind = i.Kind, @class = i.Class, pack = i.Pack.Title, licence = LicenceOf(i.Pack), picture = i.Thumb, sound = i.Sound,
                views = i.Views, features = i.Features, action = i.Action.Length > 0 ? i.Action : null, skeleton = i.Skeleton.Length > 0 ? i.Skeleton : null, packType = i.Pack.Type, fit = project.FitOf(i.Pack) }), Pretty));
            return 0;
        }

        if (hits.Count == 0)
        {
            Console.WriteLine("Nothing found: try fewer or broader words, or another --kind.");
        }

        foreach (Item i in hits)
        {
            string more = string.Join(" · ", new[] { i.Action, i.Skeleton, string.Join(", ", i.Features) }.Where(x => x.Length > 0));
            Console.WriteLine($"{T(i.Name)}  [{i.Kind}]  {T(i.Pack.Title)}  ({T(LicenceOf(i.Pack))}){(more.Length > 0 ? "\n  " + T(more) : "")}\n  {T(Id(i))}");
        }

        return 0;
    }

    private static readonly string[] ValueFlags = ["--kind", "--pack", "--licence", "--limit", "--meaning", "--like", "--sound", "--view", "--feature", "--action", "--skeleton", "--project", "--fit", "--hide", "--type", "--system"];

    /// <summary>The project to judge by (--project by name, else the one chosen in the app), with --hide words added for
    /// this run, and the fits asked for (--fit), or null for any.</summary>
    private static (Project Project, HashSet<string>? Fits) ProjectOf(string[] args)
    {
        Projects all = Projects.Load();
        Project p = all.Now;
        if (Option(args, "--project") is { } name)
        {
            p = all.List.FirstOrDefault(x => x.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"No project named {name}. There are: {string.Join(", ", all.List.Select(x => x.Name))}.");
        }

        if (Option(args, "--hide") is { } hide)
        {
            p = new Project { Name = p.Name, Styles = p.Styles, Themes = p.Themes, Fit = p.Fit, Hide = [.. p.Hide, .. hide.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)] };
        }

        HashSet<string>? fits = Option(args, "--fit") is { } f ? new(f.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase) : null;
        return (p, fits);
    }

    /// <summary>The views, the game features and the clip actions, with how many assets each holds: what there is to ask for.</summary>
    private static async Task<int> Views(string[] args)
    {
        Library lib = await LoadAsync();
        var views = Sorting.Views.Select(v => new { key = v.Key, label = v.Label, assets = lib.Items.Count(i => i.Views.Contains(v.Key)) }).ToList();
        var features = lib.Items.SelectMany(i => i.Features).CountBy(f => f).OrderByDescending(f => f.Value).Select(f => new { feature = f.Key, assets = f.Value }).ToList();
        var actions = lib.Items.Where(i => i.Action.Length > 0).CountBy(i => i.Action).OrderByDescending(a => a.Value).Select(a => new { action = a.Key, clips = a.Value }).ToList();
        var types = lib.Packs.CountBy(p => p.Type).OrderByDescending(t => t.Value).Select(t => new { type = t.Key, packs = t.Value }).ToList();
        if (args.Contains("--json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { views, features, actions, packTypes = types }, Pretty));
            return 0;
        }

        Console.WriteLine("Views (--view):\n" + string.Join('\n', views.Select(v => $"  {v.key,-11} {v.assets,8:N0}  {v.label}")));
        Console.WriteLine("Game features (--feature):\n" + string.Join('\n', features.Select(f => $"  {f.assets,8:N0}  {f.feature}")));
        Console.WriteLine("Clip actions (--action):\n" + string.Join('\n', actions.Select(a => $"  {a.clips,8:N0}  {a.action}")));
        Console.WriteLine("Pack types (packs --type):\n" + string.Join('\n', types.Select(t => $"  {t.packs,8:N0}  {t.type}")));
        return 0;
    }

    /// <summary>Packs by what they are: type, the game features their logic covers, and their fit for a project.</summary>
    private static async Task<int> Packs(string[] args)
    {
        var free = args.Where((a, i) => !a.StartsWith("--", StringComparison.Ordinal) && (i == 0 || !ValueFlags.Contains(args[i - 1]))).ToList();
        string[][] wide = [.. Words(string.Join(' ', free)).Select(Sorting.Expand)];
        string[] type = Words(Option(args, "--type")), system = Words(Option(args, "--system"));
        int limit = int.TryParse(Option(args, "--limit"), out int l) ? Math.Clamp(l, 1, 2000) : 40;
        var (project, fits) = ProjectOf(args);
        Library lib = await LoadAsync();
        var hits = lib.Packs.Where(p => !p.Published && !project.Hides(p) && (fits is null || fits.Contains(project.FitOf(p))))
            .Where(p => type.All(w => (p.Type + " " + string.Join(' ', p.Also)).Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Where(p => system.All(w => p.Systems.Any(x => x.Contains(w, StringComparison.OrdinalIgnoreCase))))
            .Where(p => Sorting.Matches($"{p.Title} {p.Seller} {string.Join(' ', p.Tags)} {p.Type} {string.Join(' ', p.Systems)}".ToLowerInvariant(), wide))
            .OrderBy(p => Array.IndexOf(Project.Fits, project.FitOf(p))).ThenByDescending(p => p.Systems.Count).ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase).Take(limit).ToList();
        if (args.Contains("--json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(hits.Select(p => new { id = p.Id, title = p.Title, type = p.Type, also = p.Also, style = p.Style, theme = p.Theme, systems = p.Systems,
                fit = project.FitOf(p), indexed = p.Indexed, assets = p.AssetCount, licence = LicenceOf(p) }), Pretty));
            return 0;
        }

        foreach (Pack p in hits)
        {
            Console.WriteLine($"{T(p.Title)}  [{p.Type}]  {project.FitOf(p)}{(p.Indexed ? $"  {p.AssetCount:N0} assets" : "  not indexed")}{(p.Systems.Count > 0 ? "\n  " + string.Join(", ", p.Systems) : "")}\n  {T(p.Id)}");
        }

        if (hits.Count == 0)
        {
            Console.WriteLine("No pack fits.");
        }

        return 0;
    }

    /// <summary>One call for "is there something for X": the project's own folders first, then the library's best
    /// packs (each with the assets that matched) and the best single assets, ranked by name and the project's fit.</summary>
    private static async Task<int> Find(string[] args)
    {
        var free = args.Where((a, i) => !a.StartsWith("--", StringComparison.Ordinal) && (i == 0 || !ValueFlags.Contains(args[i - 1]))).ToList();
        string[] query = Words(string.Join(' ', free));
        if (query.Length == 0)
        {
            throw new InvalidOperationException("shelf find takes what you need, in a few words (shelf find sky dome).");
        }

        string[][] wide = [.. query.Select(Sorting.Expand)];
        var (project, _) = ProjectOf(args);

        // what the project already holds, by file name (its folders are on local disk)
        var own = new List<string>();
        foreach (string folder in project.Folders.Where(Directory.Exists))
        {
            // ponytail: walks the folders each call (a second or two for 100k files); cache if projects grow far past that
            foreach (string f in Directory.EnumerateFiles(folder, "*", NoLinks).Take(300_000))
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is not (".uasset" or ".umap" or ".prefab" or ".mat" or ".fbx" or ".glb" or ".png" or ".cs" or ".h" or ".cpp"))
                {
                    continue;
                }

                string text = string.Join(' ', Library.Words(Path.GetFileNameWithoutExtension(f) + " " + Path.GetRelativePath(folder, Path.GetDirectoryName(f)!).Replace('/', ' ')));
                if (Sorting.Matches(text, wide))
                {
                    own.Add(Path.GetRelativePath(folder, f));
                }
                else if (ext is ".h" or ".cs" && new FileInfo(f).Length < 512 * 1024
                    && string.Join(' ', Library.Words(File.ReadAllText(f))) is var code && Sorting.Matches(code, wide))
                {
                    // game code lives in a few big files: a header that declares the thing counts too
                    own.Add(Path.GetRelativePath(folder, f) + "  (in its code)");
                }
            }
        }

        own = [.. own.OrderBy(f => -query.Count(w => Path.GetFileName(f).Contains(w, StringComparison.OrdinalIgnoreCase))).ThenBy(f => f.Length)];

        Library lib = await LoadAsync();
        var hits = lib.Items
            .Where(i => i.Published is null && !project.Hides(i) && Sorting.Matches(i.SearchText, wide))
            .Select(i => (Item: i, Score: Sorting.Score(i, query, wide)))
            .Where(h => h.Score >= 2 * query.Length)  // each typed word, or its group's, at least in a name or a folder
            .OrderByDescending(h => h.Score).ThenBy(h => h.Item.Name, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(h => Sorting.VariantKey(h.Item)).ToList();

        // a pack ranks by its five best matches, its fit and whether its own title, tags or systems match
        var packs = hits.GroupBy(h => h.Item.Pack).Select(g =>
        {
            Pack p = g.Key;
            string about = $"{p.Title} {string.Join(' ', p.Tags)} {string.Join(' ', p.Systems)}".ToLowerInvariant();
            int score = g.Take(5).Sum(h => h.Score) + project.Bonus(p) * 4 + (Sorting.Matches(about, wide) ? 6 : 0);
            return (Pack: p, Score: score, Top: g.Take(4).Select(h => h.Item).ToList(), Count: g.Count());
        }).OrderByDescending(x => x.Score).Take(8).ToList();
        var assets = hits.Select(h => (h.Item, Score: h.Score + project.Bonus(h.Item.Pack))).OrderByDescending(h => h.Score).Take(12).Select(h => h.Item).ToList();

        if (args.Contains("--json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                project = project.Name,
                inProject = own.Take(15),
                packs = packs.Select(x => new { id = x.Pack.Id, title = x.Pack.Title, type = x.Pack.Type, fit = project.FitOf(x.Pack), matches = x.Count, examples = x.Top.Select(i => new { id = Id(i), name = i.Name, kind = i.Kind }) }),
                assets = assets.Select(i => new { id = Id(i), name = i.Name, kind = i.Kind, pack = i.Pack.Title, fit = project.FitOf(i.Pack), picture = i.Thumb }),
            }, Pretty));
            return 0;
        }

        Console.WriteLine($"In {project.Name} already{(project.Folders.Count == 0 ? " (no folders set for this project)" : "")}: {(own.Count == 0 ? "nothing by that name" : $"{own.Count:N0} files")}");
        foreach (string f in own.Take(10))
        {
            Console.WriteLine("  " + T(f));
        }

        Console.WriteLine(packs.Count == 0 ? "Library: nothing fits. Try other words, or shelf search for a wider net." : "Best packs:");
        foreach (var x in packs)
        {
            Console.WriteLine($"  {T(x.Pack.Title)}  [{x.Pack.Type}]  {project.FitOf(x.Pack)}  {x.Count:N0} matching\n    {T(string.Join(", ", x.Top.Select(i => $"{i.Name} ({i.Kind})")))}");
        }

        if (assets.Count > 0)
        {
            Console.WriteLine("Best assets (shelf show <id> for details, shelf pull <id> to bring one in):");
        }

        foreach (Item i in assets)
        {
            Console.WriteLine($"  {T(i.Name)}  [{i.Kind}]  {T(i.Pack.Title)}  {project.FitOf(i.Pack)}\n    {T(Id(i))}");
        }

        return 0;
    }

    /// <summary>Search by meaning, through the shelf-meaning add-on: it ranks, shelf filters and prints. Asset Shelf
    /// carries no model or AI library; the add-on is installed on purpose, beside shelf or on the PATH.</summary>
    private static async Task<int> SearchByMeaning(string[] args)
    {
        string addOn = MeaningAddOn() ?? throw new InvalidOperationException("Search by meaning is an add-on: install shelf-meaning (its own download), beside shelf or on the PATH.");
        HashSet<string>? kinds = Option(args, "--kind") is { } k ? new(k.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase) : null;
        string[] pack = Words(Option(args, "--pack")), licence = Words(Option(args, "--licence"));
        int limit = int.TryParse(Option(args, "--limit"), out int l) ? Math.Clamp(l, 1, 500) : 20;

        var psi = new System.Diagnostics.ProcessStartInfo(addOn) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (string a in Option(args, "--meaning") is { } text ? ["query", text] : (string[])["like", Option(args, "--like")!])
        {
            psi.ArgumentList.Add(a);
        }

        psi.ArgumentList.Add("--limit");
        psi.ArgumentList.Add("2000");  // ranked wide, then filtered here
        using var p = System.Diagnostics.Process.Start(psi)!;
        string json = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException("shelf-meaning did not answer (its message is above).");
        }

        Library lib = await LoadAsync();
        var byId = lib.Items.ToDictionary(Id, StringComparer.Ordinal);
        var hits = (JsonSerializer.Deserialize<List<Ranked>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [])
            .Select(r => (Item: byId.GetValueOrDefault(r.Id), r.Score)).Where(h => h.Item is not null).Select(h => (Item: h.Item!, h.Score))
            .Where(h => kinds is null ? Library.DefaultKinds.Contains(h.Item.Kind) : kinds.Contains(h.Item.Kind))
            .Where(h => pack.All(w => (h.Item.Pack.Title + " " + h.Item.Pack.Id).Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Where(h => licence.All(w => LicenceOf(h.Item.Pack).Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Take(limit).ToList();
        if (args.Contains("--json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(hits.Select(h => new { id = Id(h.Item), score = h.Score, name = h.Item.Name, kind = h.Item.Kind, pack = h.Item.Pack.Title, licence = LicenceOf(h.Item.Pack), picture = h.Item.Thumb }), Pretty));
            return 0;
        }

        foreach (var (i, score) in hits)
        {
            Console.WriteLine($"{score:0.000}  {T(i.Name)}  [{i.Kind}]  {T(i.Pack.Title)}\n  {T(Id(i))}");
        }

        return 0;
    }

    private sealed record Ranked(string Id, double Score);

    /// <summary>The add-on program: SHELF_MEANING, beside shelf, or on the PATH; null when not installed.</summary>
    private static string? MeaningAddOn()
    {
        string exe = OperatingSystem.IsWindows() ? "shelf-meaning.exe" : "shelf-meaning";
        IEnumerable<string> places = new[] { Environment.GetEnvironmentVariable("SHELF_MEANING"), Path.Combine(AppContext.BaseDirectory, exe) }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(d => Path.Combine(d, exe)))
            .OfType<string>();
        return places.FirstOrDefault(File.Exists);
    }

    private static string LicenceOf(Pack p) =>
        p.Provenance is { Licence.Name.Length: > 0 } pr ? string.Join(" ", new[] { pr.Licence.Name, pr.Licence.Tier }.Where(x => x.Length > 0)) : p.Licence.Length > 0 ? p.Licence : "Unknown";

    // ---- show ----

    private static async Task<int> Show(string id, string[] args)
    {
        Library lib = await LoadAsync();
        bool json = args.Contains("--json");
        if (FindItem(lib, id) is { } item)
        {
            var needs = Library.Needs(item);
            Provenance? p = item.Pack.Provenance;
            var o = new
            {
                id = Id(item), name = item.Name, kind = item.Kind, @class = item.Class, raw = item.Raw, pack = item.Pack.Title, packId = item.Pack.Id,
                licence = LicenceOf(item.Pack), credit = p?.Licence.Credit ?? "", conditions = p?.Licence.Conditions ?? [],
                original = p?.Source.Originals.GetValueOrDefault(item.Path) ?? (Provenance.IsAggregator(p) ? "not recorded" : null),
                picture = item.Thumb, sound = item.Sound, info = item.Info, needs = needs.Count, safety = SafetyOf(item.Pack),
                formats = Formats(item),
            };
            Print(o, json);
            return 0;
        }

        if (lib.Packs.FirstOrDefault(pk => pk.Id == id) is { } pack)
        {
            Provenance? p = pack.Provenance;
            var o = new
            {
                id = pack.Id, title = pack.Title, licence = LicenceOf(pack), source = p?.Source.Url ?? pack.Url, creator = p?.Source.Creator ?? pack.Seller,
                aggregator = Provenance.IsAggregator(p), assets = pack.AssetCount, engine = pack.Engine, safety = SafetyOf(pack),
                kinds = lib.Items.Where(i => i.Pack == pack).GroupBy(i => i.Kind).ToDictionary(g => g.Key, g => g.Count()),
                cover = pack.Cover, description = pack.Description,
            };
            Print(o, json);
            return 0;
        }

        throw new InvalidOperationException($"No pack or asset {id} (an asset id is <pack id>/<asset path>, as search prints it).");
    }

    /// <summary>The pack's verdict for show: ok, review or danger; "not scanned" when there is none. A scan that could
    /// not see all of the pack, or is not final, is no verdict (pull refuses the pack like one that was never scanned):
    /// "incomplete" when it found nothing, and what it did find with that word after it, "danger (incomplete)".</summary>
    private static string SafetyOf(Pack pack) => Safety.Seen(pack) is not { } seen ? "not scanned"
        : !Safety.Unfinished(pack) ? seen.Level : seen.Level == "ok" ? "incomplete" : $"{seen.Level} (incomplete)";

    private static string[] Formats(Item i) => i.Raw ? ["raw"] : i.Kind is "Mesh" or "Character" or "Animation" ? ["model", "unreal"] : ["unreal"];

    private static void Print(object o, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(o, Pretty));
            return;
        }

        foreach (var prop in o.GetType().GetProperties())
        {
            object? v = prop.GetValue(o);
            string text = v switch
            {
                null => "",
                string s => s,
                System.Collections.IDictionary d => string.Join(", ", d.Keys.Cast<object>().Select(k => $"{k} {d[k]}")),
                System.Collections.IEnumerable e => string.Join(", ", e.Cast<object>()),
                _ => v.ToString() ?? "",
            };
            if (text.Length > 0)
            {
                Console.WriteLine($"{prop.Name,-12} {T(text, 1200)}");
            }
        }
    }

    // ---- pull ----

    /// <summary>How to scan a pack, for the refusal. The command is printed only when every word of it is made of
    /// characters no shell acts on: a pack nobody scanned is the one whose folder name cannot be trusted, and the line
    /// is there to be pasted (by a person or an agent), so a name holding $( ), a backtick or a quote never gets into
    /// it. Quoting such a name instead would have to be right for every shell at once.</summary>
    private static string HowToScan(Pack pack)
    {
        // a member's mirror holds only the files fetched so far: a scan of it would say nothing about the pack
        if (Team.Base is not null)
        {
            return "Ask the library's owner to scan it (tools/safety_scan.py, or indexing it again)";
        }

        // the Python a release ships, else the system's (python on Windows)
        string python = Run.BasePython;
        string scan = _settings!.Tools is { Length: > 0 } tools ? Path.Combine(tools, "safety_scan.py") : "tools/safety_scan.py";
        return new[] { python, scan, pack.FilesDir, pack.IndexDir }.All(Plain)
            ? $"Check it with: {(python.Any(c => !char.IsAsciiLetterOrDigit(c)) ? $"\"{python}\"" : python)} -I \"{scan}\" \"{pack.FilesDir}\" \"{pack.IndexDir}\""
            : "Check it with tools/safety_scan.py, giving it the pack's folder and its index folder (no command to paste is printed here: the path holds characters a shell would act on, so quote it yourself)";
    }

    /// <summary>Letters, digits, spaces and the few marks that mean nothing inside double quotes in sh, fish, cmd and
    /// PowerShell alike (a backslash only on Windows, where it is the path separator).</summary>
    private static bool Plain(string word) => word.Length > 0 && word.All(c =>
        char.IsLetterOrDigit(c) || " /._-+,@=:()".Contains(c) || (c == '\\' && OperatingSystem.IsWindows()));

    private static async Task<int> Pull(string id, string[] args)
    {
        string to = Option(args, "--to") ?? throw new InvalidOperationException("pull needs --to <folder> (the project folder, or a folder in it).");
        Library lib = await LoadAsync();
        Item item = FindItem(lib, id) ?? throw new InvalidOperationException($"No asset {id}.");
        string format = Option(args, "--format") ?? Formats(item)[0];
        if (!Formats(item).Contains(format))
        {
            throw new InvalidOperationException($"{item.Name} ({item.Kind}) can be pulled as {string.Join(" or ", Formats(item))}, not {format}.");
        }

        // nothing leaves a pack that runs code by itself, or one nobody scanned (no verdict is not a clean one), unless
        // the user says so
        if (!args.Contains("--force"))
        {
            // what a scan found is true of the pack also when the scan did not see all of it: the file that runs code
            // is named first, and "scan it again" is not the advice for a pack the scan already rates danger
            var seen = Safety.Seen(item.Pack);
            bool whole = !Safety.Unfinished(item.Pack);
            if (seen is { Level: "danger" } found)
            {
                var runs = found.Findings.Where(f => f.Level == "danger").ToList();
                string what = runs.Count == 0 ? "its safety scan says so" : $"{runs[0].Rule}: {runs[0].Path}{(runs.Count > 1 ? $", and {runs.Count - 1} more" : "")}";
                throw new InvalidOperationException($"{T(item.Pack.Title)} holds something that can run code ({T(what)}){(whole ? "" : "; its safety scan also could not read all of the pack")}. Look at it in Asset Shelf; --force pulls anyway.");
            }

            if (seen is null || !whole)
            {
                // a scan that could not see all of the pack is no verdict either: what it did not see is unscanned
                throw new InvalidOperationException(seen is not null
                    ? $"{T(item.Pack.Title)} was not checked for code all the way (its safety scan could not read all of the pack, or is not finished). {HowToScan(item.Pack)}; --force pulls anyway."
                    : $"{T(item.Pack.Title)} was never checked for code (no safety scan result for this pack). {HowToScan(item.Pack)}; --force pulls anyway.");
            }
        }

        to = Path.GetFullPath(to);
        Directory.CreateDirectory(to);
        // the licence text as recorded: a real file in the pack's index (or the library's licences/), with its checksum
        string? licenceFile = item.Pack.Provenance?.Licence.Copies.LastOrDefault(c => c.Kind == "licence") is { } copy && Provenance.CopyPath(copy, item.Pack.IndexDir, LibraryRoot) is { } recorded
            && (RealInside(item.Pack.IndexDir, recorded) || RealInside(Path.Combine(LibraryRoot, "licences"), recorded))
            && Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(recorded))) == copy.Sha256 ? recorded : null;
        // the list of what was pulled gets a line at the end, and the licence text a copy beside it: like the files,
        // never through a link (seen before anything is copied, so a refusal leaves the folder as it was)
        string list = Path.Combine(to, "AssetShelf.provenance.jsonl"), licenceDest = Path.Combine(to, "licences", $"{SafeName(item.Pack.Id)}.txt");
        if ((LinkOnTheWay(to, list) ?? (licenceFile is null ? null : LinkOnTheWay(to, licenceDest))) is { } linked)
        {
            throw new InvalidOperationException(ThroughLink(linked));
        }

        var needs = Library.Needs(item);
        if (Team.Base is not null)
        {
            await Team.FetchAsync(needs.Prepend(item));
        }

        var leftOut = new LeftOut();
        List<string> written = format switch
        {
            "raw" => CopyPlanned(PlanRaw(item, to, leftOut), to),
            "unreal" => CopyUnreal(needs.Prepend(item), to),
            _ => CopyPlanned(await Export(item, to), to),
        };

        // where it came from and under which licence, next to it: a line per pull, and the licence text once per pack
        await File.AppendAllTextAsync(list, Provenance.Line(item, item.Pack.Provenance, "shelf pull") + "\n");
        if (licenceFile is not null && CopyInside(Path.GetDirectoryName(licenceFile)!, licenceFile, to, licenceDest))
        {
            written.Add(licenceDest);
        }

        string credit = item.Pack.Provenance?.Licence.Credit ?? "";
        if (args.Contains("--json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { id = Id(item), format, files = written, leftOut = leftOut.Count, leftOutWhy = leftOut.Count > 0 ? LeftOutWhy : "", leftOutFiles = leftOut.First, licence = LicenceOf(item.Pack), credit, provenance = Path.Combine(to, "AssetShelf.provenance.jsonl") }, Pretty));
        }
        else
        {
            Console.WriteLine($"{T(item.Name)}: {written.Count} files into {to} ({T(LicenceOf(item.Pack))}){(credit.Length > 0 ? $"\ncredit: {T(credit)}" : "")}");
            if (leftOut.Count > 0)
            {
                Console.WriteLine($"left out: {leftOut.Count} {(leftOut.Count == 1 ? "file" : "files")} ({LeftOutWhy}): {T(string.Join(", ", leftOut.First.Take(3)))}{(leftOut.Count > 3 ? "…" : "")}");
            }
        }

        return 0;
    }

    // What a loose model needs, and nothing else. A pack's other files stay in the library: a game engine compiles and
    // runs scripts it finds in a project by itself (Unity: any .cs, at once under an Editor folder), so a pull must
    // never carry one in. Models and pictures as tools/index_raw.py lists them (MODELS, IMAGES), plus the other picture
    // formats models point at; a list of what is let through, so a new kind of file is left out until someone adds it.
    private static readonly HashSet<string> RawModels = new(StringComparer.OrdinalIgnoreCase) { ".fbx", ".glb", ".gltf", ".obj", ".blend" };

    private static readonly HashSet<string> RawPictures = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".tga", ".tif", ".tiff", ".exr", ".webp", ".bmp", ".psd", ".hdr", ".dds", ".ktx2" };

    // files that only mean something with their model: a glTF's buffers, an OBJ's material list. Taken when the model
    // is in the same folder or in one above it (a glTF names its buffers by path: buffers/scene.bin)
    private static readonly Dictionary<string, string> RawBeside = new(StringComparer.OrdinalIgnoreCase) { [".bin"] = ".gltf", [".mtl"] = ".obj" };

    private const string LeftOutWhy = "not a model, a picture, or a glTF's .bin or an OBJ's .mtl beside or under it: scripts and everything else stay in the library";

    /// <summary>The files a pull did not copy: how many, and the first few by name (the same ones on every run; a
    /// pack can hold any number of them).</summary>
    private sealed class LeftOut
    {
        public int Count { get; private set; }

        public SortedSet<string> First { get; } = new(StringComparer.Ordinal);

        public void Add(string path)
        {
            Count++;
            First.Add(path);
            if (First.Count > 20)
            {
                First.Remove(First.Max!);
            }
        }
    }

    /// <summary>What a pull copies: the folder the sources must be real files in, and each file with where it goes.</summary>
    private sealed record Planned(string From, List<(string Src, string Dst)> Files);

    /// <summary>Copies what was planned into <paramref name="to"/> and returns the files written. Every destination
    /// is looked at before the first byte is written: a link met half-way would stop the pull with part of the files
    /// in the project and no line in its list of pulls (or, met after that line, one more line on every retry).</summary>
    private static List<string> CopyPlanned(Planned plan, string to)
    {
        var walked = new HashSet<string>(StringComparer.Ordinal);  // a folder's way down from the target is walked once
        foreach (var (_, dst) in plan.Files.Where(f => Inside(to, f.Dst)))
        {
            if ((walked.Add(Path.GetDirectoryName(dst)!) ? LinkOnTheWay(to, dst) : IsLink(dst) ? dst : null) is { } link)
            {
                throw new InvalidOperationException(ThroughLink(link));
            }
        }

        var written = new List<string>();
        foreach (var (src, dst) in plan.Files)
        {
            if (CopyInside(plan.From, src, to, dst))  // it looks again: the project may change while the pull runs
            {
                written.Add(dst);
            }
        }

        return written;
    }

    /// <summary>A loose file (FBX, glTF, OBJ…) with the folder its textures are in, as the app hands Blender: model
    /// and picture files only. Every other file under that folder is counted in <paramref name="leftOut"/> (by its
    /// path in the pack) and is not copied.</summary>
    private static Planned PlanRaw(Item item, string to, LeftOut leftOut)
    {
        string raw = Path.Combine(item.Pack.FilesDir, "raw");
        string[] parts = item.Path.Split('/');
        if (parts.Any(p => p is "" or "." or ".." || p.Contains('\\') || p.Contains(':')))
        {
            throw new InvalidOperationException($"{T(item.Path)} is not a path inside its pack.");
        }

        string top = Path.Combine(raw, Path.Combine(parts[..Math.Min(2, parts.Length - 1)]));
        string dest = Path.Combine(to, SafeName(item.Pack.Id));
        var files = new List<(string Src, string Dst)>();
        var kinds = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal); // per folder, the extensions in it
        bool Wanted(string f)
        {
            string ext = Path.GetExtension(f);
            if (RawModels.Contains(ext) || RawPictures.Contains(ext))
            {
                return true;
            }

            if (!RawBeside.TryGetValue(ext, out string? model))
            {
                return false;
            }

            // its own folder, then each folder above it up to the top folder that is copied: a buffer in a subfolder
            // of its glTF's folder belongs to the model, and without it the model arrives with no geometry
            for (string? dir = Path.GetDirectoryName(f); dir is not null && dir.Length >= top.Length && Directory.Exists(dir); dir = Path.GetDirectoryName(dir))
            {
                if (!kinds.TryGetValue(dir, out HashSet<string>? there))
                {
                    kinds[dir] = there = Directory.EnumerateFiles(dir).Select(Path.GetExtension).ToHashSet(StringComparer.OrdinalIgnoreCase)!;
                }

                if (there.Contains(model))
                {
                    return true;
                }
            }

            return false;
        }

        // never a link (followed out of the pack), never outside the pack or the target, never over a file already there
        foreach (string f in Directory.Exists(top) ? Directory.EnumerateFiles(top, "*", NoLinks) : [Path.Combine(raw, item.Path)])
        {
            if (!Wanted(f))
            {
                leftOut.Add(Path.GetRelativePath(raw, f));
                continue;
            }

            files.Add((f, Path.Combine(dest, Path.GetRelativePath(raw, f))));
        }

        return new Planned(raw, files);
    }

    /// <summary>The asset and every package it needs into an Unreal project's Content, at the same paths (as Send to Unreal).</summary>
    private static List<string> CopyUnreal(IEnumerable<Item> items, string project)
    {
        if (!Directory.EnumerateFiles(project, "*.uproject").Any())
        {
            throw new InvalidOperationException($"{project} is not an Unreal project (no .uproject): --format unreal copies into a project's Content.");
        }

        Sender.UnrealPlan plan = Sender.PlanUnreal(items, project);
        string content = Path.Combine(project, "Content");
        if (plan.Copy.FirstOrDefault(c => !Inside(content, c.Dst) || !RealInside(items.First().Pack.FilesDir, c.Src)) is { Src: not null } bad)
        {
            throw new InvalidOperationException($"{T(bad.Src)} would not stay inside the pack and the project's Content: nothing copied.");
        }

        // Sender.ToUnreal copies each file to "<name>.part" and renames it: a link under either name, or a linked
        // folder on the way, would take the copy out of the project
        foreach (var c in plan.Copy)
        {
            if ((LinkOnTheWay(project, c.Dst) ?? LinkOnTheWay(project, c.Dst + ".part")) is { } link)
            {
                throw new InvalidOperationException(ThroughLink(link));
            }
        }

        Sender.ToUnreal(plan);
        return [.. plan.Copy.Select(c => c.Dst)];
    }

    /// <summary>A mesh, character or animation exported without Unreal (ShelfIndex: glTF, or FBX through Unreal when it
    /// must), with its textures and materials.json.</summary>
    private static async Task<Planned> Export(Item item, string to)
    {
        var (dir, _) = await Sender.ExportAsync(item, _settings!, () =>
            throw new InvalidOperationException($"{item.Name} needs Unreal Engine to export: use Asset Shelf's Send buttons, or --format unreal into an Unreal project."));
        string dest = Path.Combine(to, SafeName(item.Pack.Id), SafeName(item.Name));
        return new Planned(dir, [.. Directory.EnumerateFiles(dir, "*", NoLinks).Where(f => !Path.GetFileName(f).StartsWith('.')).Select(f => (f, Path.Combine(dest, Path.GetRelativePath(dir, f))))]);
    }

    // ---- staying inside: names and paths come from stores, packs and team servers ----

    /// <summary>One folder or file name made safe: letters, digits, '.', '-', '_' only, never starting with a dot.</summary>
    private static string SafeName(string s)
    {
        string t = new([.. s.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_')]);
        t = t.TrimStart('.');
        return t.Length == 0 ? "asset" : t[..Math.Min(t.Length, 120)];
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or inside it. A path with "." or ".." parts
    /// is refused outright: the system resolves those after following links, a text check before it.</summary>
    private static bool Inside(string root, string path)
    {
        if (path.Split('/', '\\').Any(p => p is "." or ".."))
        {
            return false;
        }

        string r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), f = Path.GetFullPath(path);
        return f == r || f.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>A real file inside <paramref name="root"/>: no link on the way from the root to it.</summary>
    private static bool RealInside(string root, string file)
    {
        if (!Inside(root, file) || !File.Exists(file))
        {
            return false;
        }

        return LinkOnTheWay(root, file) is null;
    }

    /// <summary>The first link on the way from <paramref name="root"/> down to <paramref name="path"/> (the path
    /// itself included, the root not: that is the folder the user named), or null. Parts that are not there yet are
    /// no links.</summary>
    private static string? LinkOnTheWay(string root, string path)
    {
        string r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (string? d = Path.GetFullPath(path); d is not null && d.Length > r.Length; d = Path.GetDirectoryName(d))
        {
            if (IsLink(d))
            {
                return d;
            }
        }

        return null;
    }

    // a link to nothing is neither a file nor a folder that exists, and still a link
    private static bool IsLink(string path) => (File.Exists(path) ? new FileInfo(path) : (FileSystemInfo)new DirectoryInfo(path)).LinkTarget is not null;

    private static string ThroughLink(string link) =>
        $"{T(link)} in the target folder is a link: nothing is written through it (the files would land wherever it points). Remove it, or pull into another folder.";

    private static readonly EnumerationOptions NoLinks = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };

    // per target folder, the .part files that were in it when this run first wrote there
    private static readonly Dictionary<string, List<string>> Leftovers = new(StringComparer.Ordinal);

    /// <summary>Copies <paramref name="src"/> to <paramref name="dest"/> when the source is a real file inside
    /// <paramref name="from"/>, the destination is inside <paramref name="to"/>, and nothing is there yet. A link in
    /// the target, at the destination or in a folder on the way to it, stops the pull: nothing is written through it.</summary>
    private static bool CopyInside(string from, string src, string to, string dest)
    {
        if (!RealInside(from, src) || !Inside(to, dest))
        {
            return false;
        }

        // before a folder is made or a byte is written: the target is a project other things wrote into
        if (LinkOnTheWay(to, dest) is { } link)
        {
            throw new InvalidOperationException(ThroughLink(link));
        }

        if (File.Exists(dest))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        // through a .part file: a pull that is stopped half-way never leaves a cut-off file under the real name, which
        // the next pull would take for done
        string part = NewPart(dest);
        try
        {
            using (FileStream input = File.OpenRead(src))
            using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output, 1 << 20);
            }

            File.Move(part, dest);  // not over a file that appeared meanwhile
        }
        catch (IOException) when (File.Exists(dest))
        {
            File.Delete(part);
            return false;
        }
        catch
        {
            File.Delete(part);
            throw;
        }

        return true;
    }

    /// <summary>The name of the temporary file a write of <paramref name="dest"/> goes through, in its folder:
    /// "&lt;name&gt;.&lt;twelve random characters&gt;.part", a name nobody can have put there before. Whoever writes it
    /// makes it with FileMode.CreateNew, which fails on anything already there, a link included, instead of writing
    /// into it. What an earlier write of this file that was stopped half-way left under such a name is deleted first
    /// (deleting takes a link itself, never what it points at); the folder is listed once, not for every file.</summary>
    private static string NewPart(string dest)
    {
        string dir = Path.GetDirectoryName(dest)!, name = Path.GetFileName(dest);
        if (!Leftovers.TryGetValue(dir, out List<string>? parts))
        {
            Leftovers[dir] = parts = [.. Directory.EnumerateFiles(dir).Select(Path.GetFileName).OfType<string>().Where(n => n.EndsWith(".part", StringComparison.Ordinal))];
        }

        foreach (string old in parts.Where(n => n.Length == name.Length + 18 && n.StartsWith(name + ".", StringComparison.Ordinal)))
        {
            File.Delete(Path.Combine(dir, old));
        }

        string part = Path.Combine(dir, $"{name}.{Path.GetRandomFileName()}.part");
        // a name at the file system's limit
        return System.Text.Encoding.UTF8.GetByteCount(Path.GetFileName(part)) > 255 ? Path.Combine(dir, Path.GetRandomFileName() + ".part") : part;
    }

    /// <summary>Writes <paramref name="text"/> as the file <paramref name="path"/> (whose folder is there), in place of
    /// one that is there already: the caller has seen that it may go. Never through a link: not one where the file
    /// goes, and not one lying under the temporary file's name, which is made new like a pull's.</summary>
    internal static async Task WriteNew(string path, string text)
    {
        if (IsLink(path))
        {
            throw new InvalidOperationException($"{T(path)} is a link: nothing is written through it or in its place. Remove it, or give another name.");
        }

        string part = NewPart(path);
        try
        {
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await output.WriteAsync(new System.Text.UTF8Encoding(false).GetBytes(text));
            }

            File.Move(part, path, overwrite: true);
        }
        catch
        {
            File.Delete(part);
            throw;
        }
    }

    /// <summary>Text from a pack or a store, for the terminal: no control characters, capped.</summary>
    private static string T(string? s, int max = 300) => Untrusted.Text(s ?? "", max).Replace('\n', ' ');

    // ---- mesh prep ----

    private static async Task<int> Prep(string id, string[] args)
    {
        string to = Option(args, "--to") ?? throw new InvalidOperationException("prep needs --to <folder> (outside the library).");
        Library lib = await LoadAsync();
        Item item = FindItem(lib, id) ?? throw new InvalidOperationException($"No asset {id}.");
        if (!MeshPrep.Takes(item))
        {
            throw new InvalidOperationException($"{T(item.Name)} ({item.Kind}) is not a model mesh prep can take (meshes, characters, loose model files).");
        }

        if (Team.Base is not null)
        {
            await Team.FetchAsync(Library.Needs(item).Prepend(item));
        }

        var o = new MeshPrep.Options(
            CheckOnly: args.Contains("--check"),
            Fix: args.Contains("--fix"),
            MaxTris: int.TryParse(Option(args, "--max-tris"), out int m) && m > 0 ? m : null,
            Lods: int.TryParse(Option(args, "--lods"), out int lods) ? lods : 0,
            Collision: args.Contains("--collision"),
            Target: Option(args, "--target") ?? "godot");
        var report = await MeshPrep.RunAsync(item, _settings!, () =>
            throw new InvalidOperationException($"{T(item.Name)} needs Unreal Engine to export first: use Asset Shelf's Prepare."), to, o);
        if (args.Contains("--json"))
        {
            Console.WriteLine(report.ToJsonString(Pretty));
            return 0;
        }

        foreach (string line in MeshPrep.Lines(report))
        {
            Console.WriteLine(T(line, 2000));
        }

        return 0;
    }

    // ---- the skill ----

    private static int InstallSkill()
    {
        string dest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "skills", "asset-shelf", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        using Stream s = typeof(Cli).Assembly.GetManifestResourceStream("SKILL.md")!;
        using FileStream f = File.Create(dest);
        s.CopyTo(f);
        Console.WriteLine($"Skill written to {dest}");
        return 0;
    }
}
