// Checks automatic tags without the model: the add-on's tag step on made-up vectors (threshold, top, what is redone),
// the shipped label list, and that the app reads the result as automatic tags that never replace a real one.
// Run: tests/auto-tags-check.sh
using System.Buffers.Binary;
using System.Text.Json;
using AssetShelf;

string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "asset-shelf", "scratch", "auto-tags-check");
Settings.FilePath = Path.Combine(dir, "settings.json");  // nothing of the person's own (their word groups) is read
try
{
    await Step(Path.Combine(dir, "step"));
    Console.WriteLine("ok the tag step: threshold, top, half-written files, what is done again");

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
    float[][] pictures = [[0.6f, 0.5f, 0, 0.62f], [0, 0, 0.9f, 0.43f], [0, 0, 0, 1]];  // anvil and barrel; lantern; nothing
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
    Check(done == (1, 2), $"the made-up pack is tagged (got {done})");

    Library lib = Library.Load(Path.Combine(dir, "lib", "packs"), index);
    Item thing = lib.Items.Single(i => i.Name == "SM_Thing"), other = lib.Items.Single(i => i.Name == "SM_Other"), plain = lib.Items.Single(i => i.Name == "SM_Plain");
    Check(thing.AutoTags.SequenceEqual(["barrel"]) && thing.Tags.Contains("barrel") && thing.Tags.Contains("anvil"), "a label the asset already has as a real tag is not marked automatic; a new one is");
    Check(other.AutoTags.SequenceEqual(["lantern"]) && other.Tags.Contains("lantern") && !other.Tags.Contains("barrel"), "each asset gets its own labels");
    Check(plain.AutoTags.Count == 0 && !plain.Tags.Contains("lantern") && !plain.Tags.Contains("barrel"), "an asset nothing fits gets none");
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
    const float step = 0.02f;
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
    (string Path, float[] Vector)[] assets = [("/Game/A/many.many", many), ("/Game/A/under.under", under), ("/Game/A/one.one", one)];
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
    Check(done == (1, 2) && asked == 1, $"one pack done, two assets tagged, the labels read once (got {done}, {asked})");
    Check(!File.Exists(tagsFile + ".part") && !File.Exists(Path.Combine(b, AutoTags.FileName)), "no half-written file is left, and a pack without vectors gets no tags");
    using (JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(tagsFile)))
    {
        JsonElement got = doc.RootElement.GetProperty("assets");
        string[] kept = [.. got.GetProperty("/Game/A/many.many").EnumerateObject().Select(p => p.Name)];
        Check(kept.SequenceEqual(labels.Take(AutoTags.Top).Select(l => l.Name)), $"only the closest {AutoTags.Top} labels are kept, closest first (got {string.Join(", ", kept)})");
        Check(Math.Abs(got.GetProperty("/Game/A/many.many").GetProperty("anvil").GetDouble() - many[0]) < 0.002, "the score is the cosine");
        Check(!got.TryGetProperty("/Game/A/under.under", out _), "a label just under the threshold is not a tag");
        Check(got.GetProperty("/Game/A/one.one").EnumerateObject().Select(p => p.Name).SequenceEqual([labels[2].Name]), "a picture that fits one label gets that one");
    }

    DateTime made = File.GetLastWriteTimeUtc(tagsFile);
    done = await AutoTags.TagAllAsync(root, model, labels, Embed);
    Check(done == (0, 0) && asked == 1 && File.GetLastWriteTimeUtc(tagsFile) == made, "a second run does nothing");
    done = await AutoTags.TagAllAsync(root, model, labels, Embed, new HashSet<string> { "Pack_b" });
    Check(done == (0, 0) && asked == 1, "a named pack without vectors is left alone");

    File.SetLastWriteTimeUtc(vecFile, made.AddSeconds(5));
    done = await AutoTags.TagAllAsync(root, model, labels, Embed);
    Check(done == (1, 2) && asked == 2, "a pack whose vectors are newer than its tags is done again");
    File.SetLastWriteTimeUtc(tagsFile, made.AddSeconds(10));
    done = await AutoTags.TagAllAsync(root, model, [.. labels, new AutoTags.Label("extra", "a picture of an extra")], _ => Task.FromResult<float[][]>([.. axes, axes[0]]));
    Check(done.Packs == 1, "a changed label list makes the tags again");

    File.WriteAllText(listFile, "[]");
    File.SetLastWriteTimeUtc(listFile, made.AddSeconds(20));
    var said = new List<string>();
    done = await AutoTags.TagAllAsync(root, model, labels, Embed, say: said.Add);
    Check(done.Packs == 0 && said.Count == 1 && File.Exists(tagsFile) && !File.Exists(tagsFile + ".part"), "vectors that do not match their list are reported, and the old tags stay");
}

static void Check(bool ok, string what)
{
    if (!ok)
    {
        throw new InvalidOperationException($"automatic tags check failed: {what}");
    }
}
