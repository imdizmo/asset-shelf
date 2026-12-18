// Automatic tags: the words that fit an asset's picture. A fixed list of labels (labels.txt) becomes vectors through
// the text side of the model that read the pictures; a label whose vector is clearly close to a picture's becomes a
// tag of that asset, kept per pack beside the vectors (tags-auto.json). Nothing in this file needs the model: it works
// on vectors it is given, so its check (tests/auto-tags-check.sh) runs anywhere.
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AssetShelf;

public static class AutoTags
{
    /// <summary>How close a label must be to a picture (cosine of their vectors) to become a tag. Set on a small
    /// sample: there SigLIP 2 gave a picture and the sentence that names it 0.14 to 0.18, a sentence that is only
    /// near it (a pickaxe for an axe) about 0.13, an unrelated one under 0.10. The line is drawn high on purpose: a
    /// missing tag costs less than a wrong one.</summary>
    public const float Threshold = 0.14f;

    /// <summary>At most this many tags per asset, the closest ones.</summary>
    public const int Top = 3;

    /// <summary>The list stays small enough to read through; more labels also means more near-misses.</summary>
    public const int MaxLabels = 400;

    public const string FileName = "tags-auto.json";

    /// <summary>A tag and the sentence that stands for it when it is compared with a picture.</summary>
    public sealed record Label(string Name, string Sentence);

    /// <summary>A pack's vector file (float16, one row per asset) and its list of asset paths in the same order.</summary>
    public static (string Vectors, string Items) Store(string indexDir, string model) =>
        (Path.Combine(indexDir, $"meaning-{model}.f16"), Path.Combine(indexDir, $"meaning-{model}.json"));

    // ---- the list ----

    /// <summary>Reads the label list: "[heading] pattern" starts a group, every line after it is a label ("tag" or
    /// "tag = other words for the sentence"). In the pattern {} is the label's words and {a} the same with "a" or "an"
    /// in front. Lines that start with # are notes.</summary>
    public static List<Label> ReadLabels(IEnumerable<string> lines)
    {
        var labels = new List<Label>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? pattern = null;
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line[0] == '[')
            {
                int end = line.IndexOf(']');
                pattern = end > 0 ? line[(end + 1)..].Trim() : "";
                if (!pattern.Contains("{}", StringComparison.Ordinal) && !pattern.Contains("{a}", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"The label list's heading \"{line}\" needs a pattern with {{}} or {{a}} after it.");
                }

                continue;
            }

            if (pattern is null)
            {
                throw new InvalidOperationException($"The label list has \"{line}\" before any [heading].");
            }

            int eq = line.IndexOf('=');
            string name = (eq < 0 ? line : line[..eq]).Trim().ToLowerInvariant();
            string words = (eq < 0 ? line : line[(eq + 1)..]).Trim().ToLowerInvariant();
            if (name.Length == 0 || words.Length == 0 || !seen.Add(name))
            {
                throw new InvalidOperationException($"The label list has \"{line}\" twice, or without a name.");
            }

            string article = "aeiou".Contains(words[0]) ? "an " : "a ";
            labels.Add(new Label(name, pattern.Replace("{a}", article + words, StringComparison.Ordinal).Replace("{}", words, StringComparison.Ordinal)));
        }

        if (labels.Count is 0 or > MaxLabels)
        {
            throw new InvalidOperationException($"The label list has {labels.Count} labels; it takes 1 to {MaxLabels}.");
        }

        return labels;
    }

    /// <summary>The list shipped with the add-on (labels.txt, inside the program).</summary>
    public static List<Label> BuiltInLabels()
    {
        using Stream s = typeof(AutoTags).Assembly.GetManifestResourceStream("labels.txt") ?? throw new InvalidOperationException("The label list is missing from this build.");
        using var r = new StreamReader(s);
        var lines = new List<string>();
        while (r.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return ReadLabels(lines);
    }

    /// <summary>Names what a tags file was made with (model, list, sentences, threshold, top): when any of them
    /// changes, the packs' tags are made again.</summary>
    public static string Fingerprint(string model, IReadOnlyList<Label> labels)
    {
        var text = new StringBuilder($"{model}\n{Threshold.ToString(CultureInfo.InvariantCulture)}\n{Top}\n");
        foreach (Label l in labels)
        {
            text.Append(l.Name).Append('\t').Append(l.Sentence).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    // ---- choosing ----

    /// <summary>The labels that fit, from one picture's score for every label: those at or over the threshold, the
    /// closest <see cref="Top"/> of them, closest first.</summary>
    public static List<(int Label, float Score)> Pick(ReadOnlySpan<float> scores)
    {
        var fit = new List<(int Label, float Score)>();
        for (int l = 0; l < scores.Length; l++)
        {
            if (scores[l] >= Threshold)
            {
                fit.Add((l, scores[l]));
            }
        }

        fit.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : a.Label.CompareTo(b.Label));
        if (fit.Count > Top)
        {
            fit.RemoveRange(Top, fit.Count - Top);
        }

        return fit;
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        float sum = 0;
        int d = 0;
        for (; d <= a.Length - Vector<float>.Count; d += Vector<float>.Count)
        {
            sum += Vector.Dot(new Vector<float>(a[d..]), new Vector<float>(b[d..]));
        }

        for (; d < a.Length; d++)
        {
            sum += a[d] * b[d];
        }

        return sum;
    }

    // ---- per pack ----

    /// <summary>True when the pack's tags were made after its vectors, with the same model, list and limits.</summary>
    public static bool Fresh(string indexDir, string model, string fingerprint)
    {
        var (vecFile, listFile) = Store(indexDir, model);
        string tagsFile = Path.Combine(indexDir, FileName);
        if (!File.Exists(tagsFile))
        {
            return false;
        }

        DateTime made = File.GetLastWriteTimeUtc(tagsFile);
        if (File.GetLastWriteTimeUtc(vecFile) > made || File.GetLastWriteTimeUtc(listFile) > made)
        {
            return false;
        }

        // the fingerprint is among the first things written: the start of the file is enough, however long it is
        var head = new byte[256];
        using FileStream f = File.OpenRead(tagsFile);
        int n = f.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        return Encoding.UTF8.GetString(head, 0, n).Contains($"\"fingerprint\":\"{fingerprint}\"", StringComparison.Ordinal);
    }

    /// <summary>Writes one pack's tags-auto.json from its stored vectors: asset path to the labels that fit, with their
    /// scores. One row of the vector file is in memory at a time; the file is written whole under another name, then
    /// renamed, so a reader never sees half of it. Returns how many assets have vectors and how many got a tag.</summary>
    public static (int Assets, int Tagged) TagPack(string indexDir, string model, IReadOnlyList<Label> labels, float[][] vectors, string fingerprint)
    {
        var (vecFile, listFile) = Store(indexDir, model);
        int dim = vectors[0].Length;
        string[] paths = JsonSerializer.Deserialize<string[]>(File.ReadAllText(listFile)) ?? [];
        using FileStream f = File.OpenRead(vecFile);
        if (f.Length != (long)paths.Length * dim * 2)
        {
            throw new InvalidOperationException($"{Path.GetFileName(indexDir)}: its vectors do not match its list of assets (run shelf-meaning embed on it again).");
        }

        string tagsFile = Path.Combine(indexDir, FileName), part = tagsFile + ".part";
        int tagged = 0;
        try
        {
            using (FileStream o = File.Create(part))
            using (var w = new Utf8JsonWriter(o))
            {
                w.WriteStartObject();
                w.WriteNumber("version", 1);
                w.WriteString("model", model);
                w.WriteString("fingerprint", fingerprint);
                w.WriteNumber("threshold", Math.Round((double)Threshold, 3));
                w.WriteNumber("top", Top);
                w.WriteStartObject("assets");
                var row = new byte[dim * 2];
                var v = new float[dim];
                var scores = new float[labels.Count];
                foreach (string path in paths)
                {
                    f.ReadExactly(row);
                    for (int d = 0; d < dim; d++)
                    {
                        v[d] = (float)BinaryPrimitives.ReadHalfLittleEndian(row.AsSpan(d * 2, 2));
                    }

                    for (int l = 0; l < scores.Length; l++)
                    {
                        scores[l] = Dot(v, vectors[l]);
                    }

                    var fit = Pick(scores);
                    if (fit.Count == 0)
                    {
                        continue;
                    }

                    tagged++;
                    w.WriteStartObject(path);
                    foreach (var (label, score) in fit)
                    {
                        w.WriteNumber(labels[label].Name, Math.Round((double)score, 3));
                    }

                    w.WriteEndObject();
                }

                w.WriteEndObject();
                w.WriteEndObject();
            }

            File.Move(part, tagsFile, overwrite: true);
        }
        finally
        {
            File.Delete(part);  // only still there when something failed
        }

        return (paths.Length, tagged);
    }

    /// <summary>Tags every pack under <paramref name="indexRoot"/> that has vectors (or only the named ones) and whose
    /// tags are missing or older than its vectors. <paramref name="embed"/> turns the sentences into vectors; it is
    /// asked once, and not at all when no pack needs doing. Returns (packs done, assets tagged).</summary>
    public static async Task<(int Packs, int Tagged)> TagAllAsync(string indexRoot, string model, IReadOnlyList<Label> labels,
        Func<IReadOnlyList<string>, Task<float[][]>> embed, IReadOnlySet<string>? only = null, Action<string>? say = null)
    {
        string fingerprint = Fingerprint(model, labels);
        float[][]? vectors = null;
        int packs = 0, total = 0;
        foreach (string dir in Directory.EnumerateDirectories(indexRoot).Order(StringComparer.Ordinal))
        {
            string id = Path.GetFileName(dir);
            var (vecFile, listFile) = Store(dir, model);
            if ((only is not null && !only.Contains(id)) || !File.Exists(vecFile) || !File.Exists(listFile) || Fresh(dir, model, fingerprint))
            {
                continue;
            }

            vectors ??= await embed([.. labels.Select(l => l.Sentence)]);
            try
            {
                var (assets, tagged) = TagPack(dir, model, labels, vectors, fingerprint);
                packs++;
                total += tagged;
                say?.Invoke($"{id}: {tagged} of {assets} assets tagged");
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or JsonException or UnauthorizedAccessException)
            {
                say?.Invoke(e is InvalidOperationException ? e.Message : $"{id}: not tagged ({e.Message})");  // one bad pack does not stop the rest
            }
        }

        return (packs, total);
    }
}
