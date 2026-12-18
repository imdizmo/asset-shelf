// Checks automatic tags without the model: the add-on's tag step on made-up vectors (threshold, near, top, what is redone,
// damaged packs, what the command takes and answers), the shipped label list, and that the app reads the result as
// automatic tags that never replace a real one.
// Run: tests/auto-tags-check.sh
using System.Buffers.Binary;
using System.Text.Json;
using AssetShelf;

string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "asset-shelf", "scratch", "auto-tags-check");
Settings.FilePath = Path.Combine(dir, "settings.json");  // nothing of the person's own (their word groups) is read
try
{
    await Step(Path.Combine(dir, "step"));
    Console.WriteLine("ok the tag step: threshold, near, top, half-written files, what is done again");
    await Damaged(Path.Combine(dir, "damaged"));
    Console.WriteLine("ok damaged packs: counted, said, and the packs after them still done");
    await Command(Path.Combine(dir, "command"));
    Console.WriteLine("ok the command: only --pack <id> or --all, named packs that are not there, exit codes");

    List<AutoTags.Label> shipped = AutoTags.BuiltInLabels();
    Check(shipped.Count is >= 100 and <= AutoTags.MaxLabels, $"the shipped list has a few hundred labels ({shipped.Count})");
    Check(shipped.Single(l => l.Name == "axe").Sentence == "an axe" && shipped.Single(l => l.Name == "ice").Sentence == "an ice texture"
        && shipped.Single(l => l.Name == "chest").Sentence == "a treasure chest" && shipped.Single(l => l.Name == "grass").Sentence == "grass", "its sentences read as written");
    Check(shipped.All(l => l.Name.Length <= 40 && !l.Sentence.Contains('{')), "no label is too long for the app, no pattern is left unfilled");
    Console.WriteLine($"ok the shipped label list ({shipped.Count} labels)");

    // a made-up library: one pack whose store page already says "Anvil", three assets, vectors along the labels' axes
    string index = Path.Combine(dir, "lib", "index"), pack = Path.Combine(index, "Forge_abc123");
    Directory.CreateDirectory(pack);
    File.WriteAllText(Path.Combine(pack, "pack.json"), """{"title":"Forge","tags":["Anvil"]}""");
    string[] paths = ["/Game/Forge/SM_Thing.SM_Thing", "/Game/Forge/SM_Other.SM_Other", "/Game/Forge/SM_Plain.SM_Plain"];
    File.WriteAllText(Path.Combine(pack, "index.json"), JsonSerializer.Serialize(new
    {
        assets = paths.Select(p => new { path = p, package = p[..p.LastIndexOf('.')], name = p[(p.LastIndexOf('.') + 1)..], @class = "StaticMesh", tags = new Dictionary<string, string>() }),
    }));
    List<AutoTags.Label> labels = AutoTags.ReadLabels(["[things] {a}", "anvil", "barrel", "lantern"]);
    float[][] axes = [[1, 0, 0, 0], [0, 1, 0, 0], [0, 0, 1, 0]];
    float[][] pictures = [[0.6f, 0.595f, 0, 0.535f], [0, 0, 0.9f, 0.43f], [0, 0, 0, 1]];  // anvil and, nearly as close, barrel; lantern; nothing
    const string model = "made-up";
    var (vecFile, listFile) = AutoTags.Store(pack, model);
    var bytes = new byte[pictures.Length * 4 * 2];
    for (int i = 0; i < pictures.Length; i++)
    {
        for (int d = 0; d < 4; d++)
        {
            BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan((i * 4 + d) * 2, 2), (Half)pictures[i][d]);
        }
    }

    File.WriteAllBytes(vecFile, bytes);
    File.WriteAllText(listFile, JsonSerializer.Serialize(paths));
    var done = await AutoTags.TagAllAsync(index, model, labels, _ => Task.FromResult(axes));
    Check(done == (1, 2, 0), $"the made-up pack is tagged (got {done})");

    Library lib = Library.Load(Path.Combine(dir, "lib", "packs"), index);
    Item thing = lib.Items.Single(i => i.Name == "SM_Thing"), other = lib.Items.Single(i => i.Name == "SM_Other"), plain = lib.Items.Single(i => i.Name == "SM_Plain");
    Check(thing.AutoTags.SequenceEqual(["barrel"]) && thing.Tags.Contains("barrel") && thing.Tags.Contains("anvil"), "a label the asset already has as a real tag is not marked automatic; a new one is");
    Check(other.AutoTags.SequenceEqual(["lantern"]) && other.Tags.Contains("lantern") && !other.Tags.Contains("barrel"), "each asset gets its own labels");
    Check(plain.AutoTags.Count == 0 && !plain.Tags.Contains("lantern") && !plain.Tags.Contains("barrel"), "an asset nothing fits gets none");
    Check(thing.RealTags.Contains("Anvil") && !thing.RealTags.Contains("barrel") && !other.RealTags.Contains("lantern") && other.RealTags.Count() == other.Tags.Count - 1
        && plain.RealTags.SequenceEqual(plain.Tags), "the real tags are the tags without the guessed ones (what files a sent asset)");
    Check(Sorting.Matches(other.SearchText, [Sorting.Expand("lantern")]) && !Sorting.Matches(plain.SearchText, [Sorting.Expand("lantern")]), "search finds an asset by its automatic tag");
    Console.WriteLine("ok the app reads them as automatic tags");

    File.WriteAllText(Path.Combine(pack, AutoTags.FileName), "{broken");
    lib = Library.Load(Path.Combine(dir, "lib", "packs"), index);
    Check(lib.Items.Count == 3 && lib.Items.All(i => i.AutoTags.Count == 0), "a damaged tags file is skipped, the pack still loads");
    Console.WriteLine("ok a damaged tags file");
    Console.WriteLine("all passed");
    return 0;
}
catch (InvalidOperationException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
finally
{
    if (Directory.Exists(dir))
    {
        Directory.Delete(dir, recursive: true);
    }
}

// The tag step on made-up vectors and labels, in a made-up library under dir.
static async Task Step(string dir)
{
    const string model = "made-up";
    const int dim = 16;
    const float step = AutoTags.Near / 4;  // small enough that the labels kept are all near the best one
    // AutoTags.Top + 2 labels, each along its own axis, so a picture's score for a label is that number in its vector
    List<AutoTags.Label> labels = AutoTags.ReadLabels(["# a note", "[things] a picture of {a}", .. Enumerable.Range(0, AutoTags.Top + 2).Select(i => i == 0 ? "anvil = iron anvil" : $"label{i}")]);
    Check(labels[0] == new AutoTags.Label("anvil", "a picture of an iron anvil") && labels[1].Sentence == "a picture of a label1", "the pattern makes the sentences");
    float[][] axes = [.. labels.Select((_, i) => Enumerable.Range(0, dim).Select(d => d == i ? 1f : 0f).ToArray())];
    int asked = 0;
    Task<float[][]> Embed(IReadOnlyList<string> sentences)
    {
        asked++;
        return Task.FromResult(axes);
    }

    // "many": one more label over the threshold than may be kept, falling by a step each, and one a step under it
    var many = new float[dim];
    for (int i = 0; i <= AutoTags.Top; i++)
    {
        many[i] = AutoTags.Threshold + step * (AutoTags.Top + 1 - i);
    }

    many[AutoTags.Top + 1] = AutoTags.Threshold - step;
    var under = new float[dim];
    Array.Fill(under, AutoTags.Threshold - step, 0, labels.Count);
    var one = new float[dim];
    one[2] = 1;
    // "far": a second label well over the threshold but further behind the best one than a second tag may be;
    // "near": the same second label, just inside that distance
    var far = new float[dim];
    far[1] = AutoTags.Threshold + 0.2f;
    far[3] = far[1] - AutoTags.Near - step;
    var near = new float[dim];
    near[1] = AutoTags.Threshold + 0.2f;
    near[3] = near[1] - AutoTags.Near + step;
    (string Path, float[] Vector)[] assets = [("/Game/A/many.many", many), ("/Game/A/under.under", under), ("/Game/A/one.one", one), ("/Game/A/far.far", far), ("/Game/A/near.near", near)];
    foreach (var (_, vec) in assets)
    {
        double rest = 1 - vec.Sum(x => (double)x * x);
        Check(rest >= 0, "the made-up vectors fit in a unit vector (the threshold or top was raised: lower the check's step)");
        vec[dim - 1] = (float)Math.Sqrt(rest);  // the rest of its length goes where no label is
    }

    string a = Path.Combine(dir, "index", "Pack_a"), b = Path.Combine(dir, "index", "Pack_b");
    Directory.CreateDirectory(a);
    Directory.CreateDirectory(b);  // has no vectors: left alone
    var (vecFile, listFile) = AutoTags.Store(a, model);
    var bytes = new byte[assets.Length * dim * 2];
    for (int i = 0; i < assets.Length; i++)
    {
        for (int d = 0; d < dim; d++)
        {
            BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan((i * dim + d) * 2, 2), (Half)assets[i].Vector[d]);
        }
    }

    File.WriteAllBytes(vecFile, bytes);
    File.WriteAllText(listFile, JsonSerializer.Serialize(assets.Select(x => x.Path)));
    string root = Path.Combine(dir, "index"), tagsFile = Path.Combine(a, AutoTags.FileName);

    var done = await AutoTags.TagAllAsync(root, model, labels, Embed);
    Check(done == (1, 4, 0) && asked == 1, $"one pack done, four assets tagged, the labels read once (got {done}, {asked})");
    Check(!File.Exists(tagsFile + ".part") && !File.Exists(Path.Combine(b, AutoTags.FileName)), "no half-written file is left, and a pack without vectors gets no tags");
    using (JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(tagsFile)))
    {
        JsonElement got = doc.RootElement.GetProperty("assets");
        string[] kept = [.. got.GetProperty("/Game/A/many.many").EnumerateObject().Select(p => p.Name)];
        Check(kept.SequenceEqual(labels.Take(AutoTags.Top).Select(l => l.Name)), $"only the closest {AutoTags.Top} labels are kept, closest first (got {string.Join(", ", kept)})");
        Check(Math.Abs(got.GetProperty("/Game/A/many.many").GetProperty("anvil").GetDouble() - many[0]) < 0.002, "the score is the cosine");
        Check(!got.TryGetProperty("/Game/A/under.under", out _), "a label just under the threshold is not a tag");
        Check(got.GetProperty("/Game/A/one.one").EnumerateObject().Select(p => p.Name).SequenceEqual([labels[2].Name]), "a picture that fits one label gets that one");
        Check(got.GetProperty("/Game/A/far.far").EnumerateObject().Select(p => p.Name).SequenceEqual([labels[1].Name]), "a second label far behind the best one is not a tag, though it is over the threshold");
        Check(got.GetProperty("/Game/A/near.near").EnumerateObject().Select(p => p.Name).SequenceEqual([labels[1].Name, labels[3].Name]), "a second label nearly as close as the best one is a tag too");
    }

    DateTime made = File.GetLastWriteTimeUtc(tagsFile);
    done = await AutoTags.TagAllAsync(root, model, labels, Embed);
    Check(done == (0, 0, 0) && asked == 1 && File.GetLastWriteTimeUtc(tagsFile) == made, "a second run does nothing");
    done = await AutoTags.TagAllAsync(root, model, labels, Embed, new HashSet<string> { "Pack_b" });
    Check(done == (0, 0, 0) && asked == 1, "a named pack without vectors is left alone");

    File.SetLastWriteTimeUtc(vecFile, made.AddSeconds(5));
    done = await AutoTags.TagAllAsync(root, model, labels, Embed);
    Check(done == (1, 4, 0) && asked == 2, "a pack whose vectors are newer than its tags is done again");
    File.SetLastWriteTimeUtc(tagsFile, made.AddSeconds(10));
    done = await AutoTags.TagAllAsync(root, model, [.. labels, new AutoTags.Label("extra", "a picture of an extra")], _ => Task.FromResult<float[][]>([.. axes, axes[0]]));
    Check(done.Packs == 1, "a changed label list makes the tags again");

    File.WriteAllText(listFile, "[]");
    File.SetLastWriteTimeUtc(listFile, made.AddSeconds(20));
    var said = new List<string>();
    done = await AutoTags.TagAllAsync(root, model, labels, Embed, say: said.Add);
    Check(done is (0, 0, 1) && said.Count == 1 && File.Exists(tagsFile) && !File.Exists(tagsFile + ".part"), "vectors that do not match their list are reported and counted, and the old tags stay");
}

// A made-up pack with vectors: one row per path.
static void WritePack(string pack, string model, string?[] paths, float[][] rows)
{
    Directory.CreateDirectory(pack);
    var (vecFile, listFile) = AutoTags.Store(pack, model);
    int dim = rows[0].Length;
    var bytes = new byte[rows.Length * dim * 2];
    for (int i = 0; i < rows.Length; i++)
    {
        for (int d = 0; d < dim; d++)
        {
            BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan((i * dim + d) * 2, 2), (Half)rows[i][d]);
        }
    }

    File.WriteAllBytes(vecFile, bytes);
    File.WriteAllText(listFile, JsonSerializer.Serialize(paths));
}

// Packs that cannot be done, each before a good one (packs go in name order): none may stop the run or pass unsaid.
static async Task Damaged(string dir)
{
    const string model = "made-up";
    List<AutoTags.Label> labels = AutoTags.ReadLabels(["[things] {a}", "anvil", "barrel"]);
    float[][] axes = [[1, 0, 0], [0, 1, 0]];
    float[] good = [0.8f, 0, 0.6f];
    string root = Path.Combine(dir, "index");
    string Pack(string name) => Path.Combine(root, name);

    WritePack(Pack("P1_no_path"), model, [null], [good]);  // a list that names no asset
    // rows no picture can have: an infinity, not a number, numbers far over a unit vector's; the last row is sound
    WritePack(Pack("P2_bad_rows"), model, ["/Game/inf.inf", "/Game/nan.nan", "/Game/huge.huge", "/Game/good.good"],
        [[float.PositiveInfinity, 0, 0], [float.NaN, 0, 0], [900, 900, 0], good]);
    WritePack(Pack("P3_no_room"), model, ["/Game/good.good"], [good]);
    Directory.CreateDirectory(Path.Combine(Pack("P3_no_room"), AutoTags.FileName));  // its tags cannot be put in place
    WritePack(Pack("P4_fine"), model, ["/Game/good.good"], [good]);

    var said = new List<string>();
    var done = await AutoTags.TagAllAsync(root, model, labels, _ => Task.FromResult(axes), say: said.Add);
    Check(done == (2, 2, 2), $"two packs done, two failed, and the run reached the last pack (got {done})");
    Check(said.Count(l => l.StartsWith("P1_no_path", StringComparison.Ordinal)) == 1 && said.Count(l => l.StartsWith("P3_no_room", StringComparison.Ordinal)) == 1, "each failed pack is named");
    Check(!File.Exists(Path.Combine(Pack("P1_no_path"), AutoTags.FileName)) && !File.Exists(Path.Combine(Pack("P3_no_room"), AutoTags.FileName + ".part")), "a failed pack leaves no file behind");
    using (JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Pack("P2_bad_rows"), AutoTags.FileName))))
    {
        string[] tagged = [.. doc.RootElement.GetProperty("assets").EnumerateObject().Select(p => p.Name)];
        Check(tagged.SequenceEqual(["/Game/good.good"]), $"a damaged row gets no tag, the sound row beside it does (got {string.Join(", ", tagged)})");
    }

    Check(File.Exists(Path.Combine(Pack("P4_fine"), AutoTags.FileName)), "the pack after the damaged ones has its tags");

    // the command must not call such a run finished: it says how many failed and exits 1, every time
    said.Clear();
    int code = await AutoTags.RunAsync(["--all"], root, model, labels, _ => Task.FromResult(axes), said.Add);
    Check(code == 1 && said.Any(l => l.StartsWith("2 packs could not be tagged", StringComparison.Ordinal)) && !said.Any(l => l.Contains("Nothing to do", StringComparison.Ordinal)),
        $"a run with failed packs says so and exits 1 (got {code}: {string.Join(" | ", said)})");
}

// What the command takes: --pack <id> (several) or --all, nothing else, and nothing that could mean "every pack" by accident.
static async Task Command(string dir)
{
    const string model = "made-up";
    List<AutoTags.Label> labels = AutoTags.ReadLabels(["[things] {a}", "anvil"]);
    float[][] axes = [[1, 0]];
    string root = Path.Combine(dir, "index"), a = Path.Combine(root, "Pack_a"), b = Path.Combine(root, "Pack_b"), c = Path.Combine(root, "Pack_c");
    WritePack(a, model, ["/Game/a.a"], [[1, 0]]);
    Directory.CreateDirectory(b);  // no vectors
    WritePack(c, model, ["/Game/c.c"], [[1, 0]]);
    int asked = 0;
    var said = new List<string>();
    Task<int> Run(params string[] args)
    {
        said.Clear();
        return AutoTags.RunAsync(args, root, model, labels, _ =>
        {
            asked++;
            return Task.FromResult(axes);
        }, said.Add);
    }

    bool Tagged(string pack) => File.Exists(Path.Combine(pack, AutoTags.FileName));
    foreach (string[] args in (string[][])[[], ["--pack"], ["--pack", ""], ["Pack_a"], ["--pack", "Pack_a", "--limit", "3"], ["--pack", "--all"], ["--all", "--pack", "Pack_a"], ["--pack", "Pack_a", "Pack_c"]])
    {
        int refused = await Run(args);
        Check(refused == 2 && said.Count == 1 && said[0].Contains("usage:", StringComparison.Ordinal), $"\"tags {string.Join(' ', args)}\" is refused with the usage (got {refused})");
    }

    Check(asked == 0 && !Tagged(a) && !Tagged(c), "a refused command tags nothing");

    int code = await Run("--pack", "Nope");
    Check(code == 1 && said.Count == 1 && said[0].StartsWith("Nope: no such pack", StringComparison.Ordinal) && !Tagged(a), $"a named pack that is not there is said, exit 1 (got {code}: {string.Join(" | ", said)})");
    code = await Run("--pack", "Pack_b");
    Check(code == 1 && said.Count == 1 && said[0].StartsWith("Pack_b: no vectors", StringComparison.Ordinal), $"a named pack without vectors is said, exit 1 (got {code}: {string.Join(" | ", said)})");
    code = await Run("--pack", "../index/Pack_a");
    Check(code == 1 && !Tagged(a), "a pack id is a folder's name, not a way to one");

    code = await Run("--pack", "Pack_a", "--pack", "Nope");
    Check(code == 1 && Tagged(a) && !Tagged(c) && said.Any(l => l.StartsWith("Nope:", StringComparison.Ordinal)), "the packs that are there are done, only those named");
    code = await Run("--pack", "Pack_a");
    Check(code == 0 && said.Count == 1 && said[0].StartsWith("Nothing to do", StringComparison.Ordinal), "a named pack that has its tags: nothing to do, exit 0");
    code = await Run("--all");
    Check(code == 0 && Tagged(c) && !Tagged(b) && asked == 2, $"--all does the rest (got {code}, asked {asked})");
}

static void Check(bool ok, string what)
{
    if (!ok)
    {
        throw new InvalidOperationException($"automatic tags check failed: {what}");
    }
}
