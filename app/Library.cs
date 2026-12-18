using System.Text.Json;
using System.Text.RegularExpressions;

namespace AssetShelf;

/// <summary>One pack: a folder <c>packs/&lt;id&gt;</c> with its files and <c>index/&lt;id&gt;</c> with its index.</summary>
public sealed class Pack
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string Category { get; init; } = "";
    public string Licence { get; init; } = "";
    public string Url { get; init; } = "";
    public string Seller { get; init; } = "";
    public string Description { get; init; } = "";
    public string Acquired { get; init; } = "";
    public string? Cover { get; init; }
    public IReadOnlyList<string> Gallery { get; init; } = [];
    public bool Indexed { get; set; }

    /// <summary>The newest Unreal version that saved any of the pack's files (ShelfIndex), or null.</summary>
    public string? Engine { get; set; }
    public int AssetCount { get; set; }

    /// <summary>Files the raw indexer saw in the pack (0 = not recorded).</summary>
    public int FilesSeen { get; set; }

    /// <summary>Set when the pack's index.json or pack.json could not be read (cut short by a stopped index run, or
    /// damaged): what to tell the user. The pack still shows, the rest of the library loads as usual.</summary>
    public string? Unreadable { get; set; }

    /// <summary>Changes whenever the pack is indexed again, which every sync does after an update (the index file's
    /// time and size): what was exported from the pack before is not reused after it. Empty when there is no index.</summary>
    public string Stamp { get; set; } = "";

    /// <summary>Why the pack is not shown properly (index not readable, not indexed, nothing found, far more files than
    /// assets), or null.</summary>
    public string? NotShown => Unreadable ?? (!Indexed ? "Not indexed" : AssetCount == 0 ? "Indexed, nothing found"
        : FilesSeen >= AssetCount * 5 && FilesSeen - AssetCount > 20 ? $"{FilesSeen:N0} files, {AssetCount:N0} shown" : null);
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>True for "Team maps" and "Team props": what teammates published to the team server, not a store pack.</summary>
    public bool Published { get; init; }
    public required string FilesDir { get; init; }
    public required string IndexDir { get; init; }

    /// <summary>Where the pack came from and its licence (index/&lt;pack&gt;/provenance.json); null when not recorded yet.</summary>
    public Provenance? Provenance { get; set; }

    /// <summary>What the pack is (Sorting): its main type, the others it also counts as, its look, and the game features its logic covers.</summary>
    public string Type { get; set; } = "";
    public List<string> Also { get; } = [];
    public string Style { get; set; } = "";
    public string Theme { get; set; } = "";
    public List<string> Systems { get; } = [];
    public Dictionary<string, Item> ByPackage { get; } = new(StringComparer.Ordinal);
}

/// <summary>One asset in the grid.</summary>
public sealed class Item
{
    public required Pack Pack { get; init; }
    public required string Path { get; init; }
    public required string Package { get; init; }
    public required string Name { get; init; }
    public required string Class { get; init; }
    public required string Kind { get; init; }
    public bool Raw { get; init; }
    public string? Thumb { get; init; }
    public IReadOnlyDictionary<string, string> Info { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> Deps { get; init; } = [];
    public IReadOnlyList<string> Refs { get; init; } = [];
    public HashSet<string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The tags among <see cref="Tags"/> that were guessed from the asset's picture (tags-auto.json, written
    /// by the shelf-meaning add-on) and not read from its name, folders or store page: a list can leave them out.</summary>
    public IReadOnlyList<string> AutoTags { get; set; } = [];

    /// <summary><see cref="Tags"/> without the guessed ones: what the asset's name, folders and store page say. For
    /// anything that decides from the tags (where a sent asset is filed), which a guess must not change.</summary>
    public IEnumerable<string> RealTags => AutoTags.Count == 0 ? Tags : Tags.Where(t => !AutoTags.Contains(t));
    public string SearchText { get; set; } = "";

    /// <summary>The views the asset belongs in (Sorting.Views keys); for logic the game features its name fits; for a clip
    /// what it is for and the skeleton it plays on.</summary>
    public HashSet<string> Views { get; } = new(StringComparer.Ordinal);
    public List<string> Features { get; } = [];
    public string Action { get; set; } = "";
    public string Skeleton { get; set; } = "";

    /// <summary>What was measured from a sound's audio (index/&lt;pack&gt;/sounds.json, ShelfIndex sounds); null when not measured.</summary>
    public SoundFacts? Sound { get; set; }

    /// <summary>A map or prop on the team server (see <see cref="Team"/>); null for a pack's asset.</summary>
    public Team.Published? Published { get; init; }

    /// <summary>The same asset in other packs (same kind, name, triangles, vertices and size); empty for most.</summary>
    public List<Item> Twins { get; } = [];
}

/// <summary>Loads every pack's index and works out what an asset brings along.</summary>
public sealed partial class Library
{
    /// <summary>Kinds in grid order. The first ones are shown by default; materials, textures and the rest on demand.</summary>
    public static readonly string[] Kinds = ["Mesh", "Character", "Animation", "VFX", "Sound", "Blueprint", "Map", "Prop", "Material", "Texture", "Other"];
    public static readonly HashSet<string> DefaultKinds = ["Mesh", "Character", "Animation", "VFX", "Sound", "Blueprint", "Map", "Prop"];

    public List<Pack> Packs { get; } = [];
    public List<Item> Items { get; } = [];

    public static string KindOf(string cls) => cls switch
    {
        "StaticMesh" => "Mesh",
        "SkeletalMesh" => "Character",
        "AnimSequence" or "AnimMontage" or "AnimComposite" or "BlendSpace" or "BlendSpace1D" or "AimOffsetBlendSpace" or "AnimBlueprint" or "PoseAsset" => "Animation",
        "NiagaraSystem" or "ParticleSystem" => "VFX",
        "SoundWave" or "SoundCue" or "MetaSoundSource" or "DialogueWave" => "Sound",
        "Blueprint" or "WidgetBlueprint" => "Blueprint",
        "World" => "Map",
        "Material" or "MaterialInstanceConstant" or "MaterialFunction" or "MaterialParameterCollection" => "Material",
        "Texture2D" or "TextureCube" or "TextureRenderTarget2D" or "Texture2DArray" => "Texture",
        _ => "Other",
    };

    /// <summary>Reads <paramref name="indexRoot"/>/*/index.json; pack files are in <paramref name="packsRoot"/>/&lt;id&gt;.
    /// Packs are read several at a time (the index is usually on a network share, where each file costs a round trip);
    /// <paramref name="progress"/> gets (packs read, packs in all).</summary>
    public static Library Load(string packsRoot, string indexRoot, IProgress<(int Done, int Total)>? progress = null)
    {
        var lib = new Library();
        if (!Directory.Exists(indexRoot))
        {
            return lib;
        }

        var all = Log.Time("library", "read");
        string[] dirs = [.. Directory.GetDirectories(indexRoot).Order(StringComparer.Ordinal)];
        Log.Write("library", $"{dirs.Length} pack folders in {indexRoot}", all.Ms);
        var read = new (Pack Pack, List<Item> Items)?[dirs.Length];
        int done = 0;
        progress?.Report((0, dirs.Length));
        Parallel.For(0, dirs.Length, new ParallelOptions { MaxDegreeOfParallelism = 12 }, i =>
        {
            var t = System.Diagnostics.Stopwatch.StartNew();
            read[i] = ReadDir(dirs[i], packsRoot);
            if (t.ElapsedMilliseconds >= 500)
            {
                Log.Write("library", $"slow pack: {System.IO.Path.GetFileName(dirs[i])} ({read[i]?.Item2.Count ?? 0} assets)", t.Elapsed.TotalMilliseconds);
            }
            progress?.Report((Interlocked.Increment(ref done), dirs.Length));
        });
        foreach (var r in read)
        {
            if (r is { } x)
            {
                lib.Packs.Add(x.Pack);
                lib.Items.AddRange(x.Items);
            }
        }

        int twins = MarkTwins(lib.Items);
        all.Then($"{lib.Packs.Count} packs, {lib.Items.Count:N0} assets read ({lib.Packs.Count(p => p.Indexed)} indexed), {twins:N0} in other packs too");
        all.Dispose();
        return lib;
    }

    /// <summary>What a damaged file throws while it is read: bad JSON, a missing or wrongly typed field (a null where a
    /// name belongs surfaces as a null reference further on), the disk or the network share.</summary>
    private static bool BadFile(Exception e) => e is JsonException or InvalidOperationException or KeyNotFoundException
        or FormatException or ArgumentException or NullReferenceException or IOException or UnauthorizedAccessException;

    /// <summary>One pack. A file of it that cannot be read (an index run that was stopped leaves a cut-off index.json)
    /// costs that pack its assets, never the whole library: the pack comes back marked <see cref="Pack.Unreadable"/>.</summary>
    private static (Pack, List<Item>)? ReadDir(string dir, string packsRoot)
    {
        string file = System.IO.Path.Combine(dir, "index.json");
        string id = System.IO.Path.GetFileName(dir);
        string filesDir = System.IO.Path.Combine(packsRoot, id);
        Pack pack;
        try
        {
            // one look at the file gives whether it is there and its stamp: each look is a round trip on a share
            var index = new FileInfo(file);
            if (!index.Exists && !File.Exists(System.IO.Path.Combine(dir, "pack.json")))
            {
                return null;
            }

            try
            {
                pack = ReadPack(dir, id, filesDir);
            }
            catch (Exception e) when (BadFile(e))
            {
                Log.Write("library", $"{id}: pack.json not read ({e.GetType().Name}: {e.Message})");
                pack = new Pack { Id = id, Title = id, FilesDir = filesDir, IndexDir = dir, Unreadable = "its pack.json could not be read" };
            }

            pack.Provenance = Provenance.Load(dir);
            if (!index.Exists)
            {
                Sorting.Sort(pack, []);
                return (pack, []);  // a pack known from its pack.json only: shown in the Packs view, no assets yet
            }

            pack.Stamp = $"{new DateTimeOffset(index.LastWriteTimeUtc).ToUnixTimeSeconds()}-{index.Length}";
        }
        catch (Exception e) when (BadFile(e))
        {
            Log.Write("library", $"{id}: not read ({e.GetType().Name}: {e.Message})");
            return Unread(new Pack { Id = id, Title = id, FilesDir = filesDir, IndexDir = dir });
        }

        try
        {
            pack.Indexed = true;
            List<Item> items = ReadIndex(file, dir, pack);
            Sorting.Sort(pack, items);
            return (pack, items);
        }
        catch (Exception e) when (BadFile(e))
        {
            Log.Write("library", $"{id}: index.json not read ({e.GetType().Name}: {e.Message})");
            return Unread(pack);
        }
    }

    /// <summary>The pack without assets, under "Not shown properly" with the reason; whatever was read of its index
    /// before it failed is dropped.</summary>
    private static (Pack, List<Item>) Unread(Pack pack)
    {
        pack.Indexed = false;
        pack.Unreadable = "its index could not be read";
        pack.AssetCount = pack.FilesSeen = 0;
        pack.Engine = null;
        pack.ByPackage.Clear();
        pack.Also.Clear();
        pack.Systems.Clear();
        Sorting.Sort(pack, []);
        return (pack, []);
    }

    private static List<Item> ReadIndex(string file, string dir, Pack pack)
    {
        var items = new List<Item>();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(file));
        bool raw = doc.RootElement.TryGetProperty("source", out JsonElement src) && src.GetString() == "raw";
        if (doc.RootElement.TryGetProperty("files_seen", out JsonElement seen) && seen.TryGetInt32(out int n))
        {
            pack.FilesSeen = n;
        }

        // only ShelfIndex records the pack's own version; the Unreal indexer wrote the version of the engine it ran in
        if (doc.RootElement.TryGetProperty("reader", out JsonElement rd) && rd.GetString() == "ShelfIndex" && doc.RootElement.TryGetProperty("engine", out JsonElement en))
        {
            pack.Engine = en.GetString();
        }
        foreach (JsonElement a in doc.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (a.TryGetProperty("error", out _))
            {
                continue;
            }

            string cls = a.GetProperty("class").GetString()!;
            var item = new Item
            {
                Pack = pack,
                Path = a.GetProperty("path").GetString()!,
                Package = a.GetProperty("package").GetString()!,
                Name = a.GetProperty("name").GetString()!,
                Class = cls,
                Kind = KindOf(cls),
                Raw = raw,
                Thumb = a.TryGetProperty("thumb", out JsonElement t) ? System.IO.Path.Combine(dir, t.GetString()!) : null,
                Info = a.GetProperty("tags").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? ""),
                Deps = Strings(a, "deps"),
                Refs = Strings(a, "refs"),
            };
            AddTags(item);
            pack.ByPackage[item.Package] = item;
            pack.AssetCount++;
            items.Add(item);
        }

        ReadSounds(dir, pack);
        ReadAutoTags(dir, pack, items);
        return items;
    }

    /// <summary>index/&lt;pack&gt;/tags-auto.json, when the shelf-meaning add-on guessed tags from the pack's pictures
    /// ("assets": asset path to its labels with scores): the labels onto the items' tags and search text, marked as
    /// automatic. A label the asset already has as a real tag stays a real tag. Only the words are kept: the scores
    /// and the vectors they came from stay on disk.</summary>
    private static void ReadAutoTags(string dir, Pack pack, List<Item> items)
    {
        const int most = 8, longest = 40;  // per asset, and per label: a damaged file cannot flood the tag list
        string file = System.IO.Path.Combine(dir, "tags-auto.json");
        if (!File.Exists(file))
        {
            return;
        }

        try
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllBytes(file));
            var byPath = new Dictionary<string, Item>(items.Count, StringComparer.Ordinal);
            foreach (Item i in items)
            {
                byPath[i.Path] = i;
            }

            var words = new Dictionary<string, string>(StringComparer.Ordinal);  // one string per label, shared by the pack's assets
            foreach (JsonProperty a in d.RootElement.GetProperty("assets").EnumerateObject())
            {
                if (!byPath.TryGetValue(a.Name, out Item? item))
                {
                    continue;
                }

                var auto = new List<string>();
                foreach (JsonProperty l in a.Value.EnumerateObject())
                {
                    string label = l.Name.Trim().ToLowerInvariant();
                    if (label.Length == 0 || label.Length > longest || auto.Count >= most)
                    {
                        continue;
                    }

                    if (!words.TryGetValue(label, out string? word))
                    {
                        words[label] = word = label;
                    }

                    if (item.Tags.Add(word))
                    {
                        auto.Add(word);
                        item.SearchText += " " + word;
                    }
                }

                if (auto.Count > 0)
                {
                    item.AutoTags = [.. auto];
                }
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or IOException)
        {
            Log.Write("library", $"{pack.Id}: tags-auto.json not read ({e.Message})");
        }
    }

    /// <summary>index/&lt;pack&gt;/sounds.json, when the pack's sounds were measured: their facts onto the items.</summary>
    private static void ReadSounds(string dir, Pack pack)
    {
        string file = System.IO.Path.Combine(dir, "sounds.json");
        if (!File.Exists(file))
        {
            return;
        }

        try
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllBytes(file));
            foreach (JsonProperty s in d.RootElement.GetProperty("sounds").EnumerateObject())
            {
                if (pack.ByPackage.Values.FirstOrDefault(i => i.Path == s.Name) is { } item)
                {
                    JsonElement v = s.Value;
                    double? N(string k) => v.TryGetProperty(k, out JsonElement e) && e.ValueKind == JsonValueKind.Number ? e.GetDouble() : null;
                    item.Sound = new SoundFacts(N("seconds") ?? 0, N("loudDb") ?? -120, N("pitchHz"), N("brightnessHz") ?? 0, N("attackMs"),
                        v.TryGetProperty("loops", out JsonElement l) && l.ValueKind == JsonValueKind.True, (int)(N("channels") ?? 1));
                }
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or IOException)
        {
            Log.Write("library", $"{pack.Id}: sounds.json not read ({e.Message})");
        }
    }

    /// <summary>Links meshes that several packs ship (the same kind, name, triangle and vertex counts and size) and tags
    /// them "duplicate". Returns how many assets have a twin.</summary>
    // ponytail: matched on the asset-registry numbers; file contents differ anyway (each pack saves its own path inside)
    private static int MarkTwins(List<Item> items)
    {
        int n = 0;
        foreach (var g in items.Where(i => i.Kind is "Mesh" or "Character" && i.Info.ContainsKey("Triangles"))
                     .GroupBy(i => (i.Class, i.Name.ToLowerInvariant(), i.Info["Triangles"], i.Info.GetValueOrDefault("Vertices"), i.Info.GetValueOrDefault("ApproxSize"))))
        {
            List<Item> same = [.. g];
            if (same.Select(i => i.Pack).Distinct().Count() < 2)
            {
                continue;
            }

            foreach (Item i in same)
            {
                i.Twins.AddRange(same.Where(o => o.Pack != i.Pack));
                i.Tags.Add("duplicate");
                i.SearchText += " duplicate";
                n++;
            }
        }

        return n;
    }

    private static Pack ReadPack(string indexDir, string id, string filesDir)
    {
        string meta = System.IO.Path.Combine(indexDir, "pack.json");
        if (!File.Exists(meta))
        {
            return new Pack { Id = id, Title = id, FilesDir = filesDir, IndexDir = indexDir };
        }

        using JsonDocument d = JsonDocument.Parse(File.ReadAllBytes(meta));
        JsonElement r = d.RootElement;
        string S(string k) => r.TryGetProperty(k, out JsonElement v) ? v.GetString() ?? "" : "";
        return new Pack
        {
            Id = id,
            Title = S("title") is { Length: > 0 } title ? title : id,
            Category = S("category"),
            Licence = S("licence"),
            Url = S("url"),
            Seller = S("seller"),
            Description = S("description"),
            Acquired = S("acquired"),
            Cover = S("cover") is { Length: > 0 } c ? System.IO.Path.Combine(indexDir, c) : null,
            Gallery = r.TryGetProperty("gallery", out JsonElement gl) && gl.ValueKind == JsonValueKind.Array
                ? gl.EnumerateArray().Select(x => System.IO.Path.Combine(indexDir, x.GetString()!)).ToList() : [],
            Tags = r.TryGetProperty("tags", out JsonElement tg) ? tg.EnumerateArray().Select(x => x.GetString()!).ToList() : [],
            FilesDir = filesDir,
            IndexDir = indexDir,
        };
    }

    private static List<string> Strings(JsonElement a, string key) =>
        a.TryGetProperty(key, out JsonElement v) ? v.EnumerateArray().Select(x => x.GetString()!).ToList() : [];

    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
    {
        "game", "content", "meshes", "mesh", "textures", "texture", "materials", "material", "instances", "maps", "map", "blueprints",
        "animations", "anims", "anim", "fbx", "source", "raw", "the", "and", "for", "lod", "inst", "master", "static", "skeletal",
    };

    // ponytail: words from names and folders by CamelCase/underscore splitting; a curated synonym list if search misses
    private static void AddTags(Item item)
    {
        foreach (string t in item.Pack.Tags)
        {
            item.Tags.Add(t);
        }

        foreach (string part in item.Pack.Category.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            item.Tags.Add(part);
        }

        item.Tags.Add(item.Kind);
        string folders = item.Raw ? System.IO.Path.GetDirectoryName(item.Path) ?? "" : item.Package[..Math.Max(0, item.Package.LastIndexOf('/'))];
        foreach (string w in Words(item.Name + " " + folders.Replace('/', ' ')))
        {
            item.Tags.Add(w);
        }

        item.SearchText = string.Join(' ', [item.Name, item.Pack.Title, item.Class, .. item.Tags]).ToLowerInvariant();
    }

    public static IEnumerable<string> Words(string s)
    {
        foreach (Match m in WordRx().Matches(s))
        {
            string w = m.Value.ToLowerInvariant();
            if (w.Length >= 3 && !Noise.Contains(w) && !w.All(char.IsDigit))
            {
                yield return w;
            }
        }
    }

    [GeneratedRegex("[A-Z]?[a-z]+|[A-Z]+(?![a-z])|[0-9]+")]
    private static partial Regex WordRx();

    /// <summary>Every package of the same pack that <paramref name="item"/> needs, directly or not (hard references).</summary>
    public static List<Item> Needs(Item item)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { item.Package };
        var order = new List<Item>();
        var todo = new Stack<string>(item.Deps);
        while (todo.Count > 0)
        {
            string p = todo.Pop();
            if (!seen.Add(p) || !item.Pack.ByPackage.TryGetValue(p, out Item? dep))
            {
                continue;
            }

            order.Add(dep);
            foreach (string d in dep.Deps)
            {
                todo.Push(d);
            }
        }

        return order;
    }

    /// <summary>Assets that work with <paramref name="item"/> without being needed by it, by group name.</summary>
    public static Dictionary<string, List<Item>> WorksWith(Item item)
    {
        var groups = new Dictionary<string, List<Item>>();
        string? skeleton = item.Class == "Skeleton" ? item.Package : SkeletonPackage(item);
        if (skeleton is not null && item.Kind is "Character" or "Other")
        {
            groups["Animations for this skeleton"] = item.Pack.ByPackage.Values
                .Where(i => i.Kind == "Animation" && SkeletonPackage(i) == skeleton).OrderBy(i => i.Name, StringComparer.Ordinal).ToList();
            groups["Other meshes on this skeleton"] = item.Pack.ByPackage.Values
                .Where(i => i.Kind == "Character" && i != item && SkeletonPackage(i) == skeleton).ToList();
        }

        groups["Blueprints using it"] = item.Refs.Select(r => item.Pack.ByPackage.GetValueOrDefault(r))
            .OfType<Item>().Where(i => i.Kind == "Blueprint").ToList();
        return groups.Where(g => g.Value.Count > 0).ToDictionary(g => g.Key, g => g.Value);
    }

    private static string? SkeletonPackage(Item i)
    {
        // registry value looks like /Script/Engine.Skeleton'/Game/X/SK_Y.SK_Y'
        if (!i.Info.TryGetValue("Skeleton", out string? s) || s.Length == 0)
        {
            return null;
        }

        int q = s.IndexOf('\'', StringComparison.Ordinal);
        string path = q >= 0 ? s[(q + 1)..].TrimEnd('\'') : s;
        int dot = path.LastIndexOf('.');
        return dot > 0 ? path[..dot] : path;
    }
}

/// <summary>A sound's measured facts: seconds, loudness of its loudest 400 ms (dBFS), pitch (null when nothing repeats
/// clearly), spectral centroid, attack, and whether it plays on into itself.</summary>
public sealed record SoundFacts(double Seconds, double LoudDb, double? PitchHz, double BrightnessHz, double? AttackMs, bool Loops, int Channels)
{
    /// <summary>The filter words, in groups: within a group any may match, across groups all must.</summary>
    public static readonly (string Group, string Key, string Label, string Tip)[] Words =
    [
        ("length", "short", "Short", "Under a second."),
        ("length", "medium", "Medium", "One to five seconds."),
        ("length", "long", "Long", "Over five seconds."),
        ("loudness", "quiet", "Quiet", "Its loudest moment is under -24 dB."),
        ("loudness", "loud", "Loud", "Its loudest moment is over -12 dB."),
        ("pitch", "low", "Low", "A clear pitch under 250 Hz."),
        ("pitch", "mid", "Middle", "A clear pitch from 250 Hz to 1 kHz."),
        ("pitch", "high", "High", "A clear pitch over 1 kHz."),
        ("pitch", "unpitched", "No clear pitch", "Noise, hits, most effects."),
        ("tone", "dark", "Dark", "Most of its energy under 1.5 kHz."),
        ("tone", "bright", "Bright", "Most of its energy over 4 kHz."),
        ("loop", "loops", "Loops", "Plays on into itself cleanly."),
        ("loop", "oneshot", "One-shot", "Does not loop cleanly."),
        ("channels", "mono", "Mono", "One channel."),
        ("channels", "stereo", "Stereo", "Two channels or more."),
    ];

    public bool Is(string key) => key switch
    {
        "short" => Seconds < 1,
        "medium" => Seconds is >= 1 and <= 5,
        "long" => Seconds > 5,
        "quiet" => LoudDb < -24,
        "loud" => LoudDb > -12,
        "low" => PitchHz < 250,
        "mid" => PitchHz is >= 250 and <= 1000,
        "high" => PitchHz > 1000,
        "unpitched" => PitchHz is null,
        "dark" => BrightnessHz < 1500,
        "bright" => BrightnessHz > 4000,
        "loops" => Loops,
        "oneshot" => !Loops,
        "mono" => Channels == 1,
        "stereo" => Channels >= 2,
        _ => false,
    };

    /// <summary>True when the facts fit the chosen words (none chosen: always; not measured: never).</summary>
    public static bool Fits(SoundFacts? s, IReadOnlyCollection<string> on) =>
        on.Count == 0 || (s is not null && Words.Where(w => on.Contains(w.Key)).GroupBy(w => w.Group).All(g => g.Any(w => s.Is(w.Key))));
}
