using System.Text.Json;

namespace AssetShelf;

/// <summary>A pack's safety findings (tools/safety_scan.py writes index/&lt;pack&gt;/safety.json): anything that can run
/// code once the pack is in a project. Read when a pack is looked at, and read again whenever the file has changed.</summary>
public static class Safety
{
    public sealed record Finding(string Level, string Rule, string Path, string Detail);

    /// <summary>What was read for a pack, with the safety.json it was read from (its time and size; null: no file).
    /// <see cref="Found"/> is what the scan wrote; with <see cref="Unfinished"/> it does not stand as a verdict (the
    /// scan did not see all of the pack), but what it did find is still true of the pack.</summary>
    private sealed record Kept((DateTime Written, long Size)? File, (string Level, List<Finding> Findings)? Found, bool Unfinished);

    // by pack id. An entry holds only while safety.json is what it was: a scan, a sync, an index run or another
    // program writes or removes that file while the app is open, and the old verdict must not be shown for the new files
    private static readonly Dictionary<string, Kept> Cache = [];

    // more packs than anyone looks at in a row; past it the list starts again, so it never grows with the library
    private const int MostKept = 256;

    /// <summary>Drops what was read for the pack: it was scanned again. (A changed safety.json is noticed anyway; this
    /// is for a disk that keeps times to the second, where a new file of the same size could pass for the old one.)</summary>
    public static void Forget(Pack pack)
    {
        lock (Cache)
        {
            Cache.Remove(pack.Id);
        }
    }

    /// <summary>Takes away the verdicts of the packs in <paramref name="folders"/> (pack folder names, under the index
    /// folder <paramref name="index"/>): their files were replaced, and what a scan said about the old files says
    /// nothing about the new ones. Until they are scanned again they read as not checked.</summary>
    public static void Withdraw(string index, IEnumerable<string> folders)
    {
        foreach (string n in folders)
        {
            // one folder name, never a path: the names come from lists the tools write
            if (n.Length == 0 || n is "." or ".." || n.IndexOfAny(['/', '\\']) >= 0)
            {
                continue;
            }

            string f = System.IO.Path.Combine(index, n, "safety.json");
            try
            {
                if (File.Exists(f))
                {
                    File.Delete(f);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write("safety", $"{n}: the verdict of its earlier files could not be taken away ({e.Message})");
            }
        }
    }

    /// <summary>The pack's level ("danger", "review", "ok") and findings, or null when it was not scanned, its result
    /// cannot be read as one of those three, or the result is not a finished one (see <see cref="Unfinished"/>).</summary>
    public static (string Level, List<Finding> Findings)? Of(Pack pack) => Read(pack) is { Unfinished: false } r ? r.Found : null;

    /// <summary>True when the pack has a scan result that does not stand as a verdict: the scan could not see all of
    /// the pack, or the result is marked as not final. Such a pack counts as not checked.</summary>
    public static bool Unfinished(Pack pack) => Read(pack).Unfinished;

    /// <summary>What the pack's scan found, finished or not; null when there is no result that can be read. An
    /// unfinished scan clears nothing (<see cref="Of"/> is null for it), but a file it found that runs code is there
    /// all the same: its level and findings are shown and refused on like a finished one's.</summary>
    public static (string Level, List<Finding> Findings)? Seen(Pack pack) => Read(pack).Found;

    private static Kept Read(Pack pack)
    {
        string f = System.IO.Path.Combine(pack.IndexDir, "safety.json");
        (DateTime, long)? now = Stamp(f);
        lock (Cache)
        {
            if (Cache.TryGetValue(pack.Id, out Kept? hit) && Nullable.Equals(hit.File, now))
            {
                return hit;
            }
        }

        Kept r = now is null ? new Kept(null, null, false) : Parse(f, pack.Id) with { File = now };
        lock (Cache)
        {
            if (Cache.Count >= MostKept)
            {
                Cache.Clear();
            }

            return Cache[pack.Id] = r;
        }
    }

    // what tells one safety.json from the next; null when there is none (or it cannot be looked at)
    private static (DateTime, long)? Stamp(string file)
    {
        try
        {
            var i = new FileInfo(file);
            return i.Exists ? (i.LastWriteTimeUtc, i.Length) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Kept Parse(string f, string id)
    {
        try
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllBytes(f));
            var list = d.RootElement.GetProperty("findings").EnumerateArray().Select(x => new Finding(
                x.GetProperty("level").GetString() ?? "", x.GetProperty("rule").GetString() ?? "",
                x.GetProperty("path").GetString() ?? "", x.TryGetProperty("detail", out var dt) ? dt.GetString() ?? "" : "")).ToList();
            // only a verdict the scan can give counts: no level, or a word it never writes, is no verdict
            string? level = d.RootElement.GetProperty("level").GetString();
            if (level is not ("ok" or "review" or "danger"))
            {
                Log.Write("safety", $"{id}: safety.json has no level the scan writes; read as not checked");
                return new Kept(null, null, false);
            }

            // and only a finished one: "complete" is false when a folder could not be listed, so part of the pack was
            // never seen (a result from before the scan wrote it has none, and stands as it did); "provisional" marks a
            // result that is still to be replaced. Anything else beside the level and the findings is a mark this
            // version does not know: it is not taken for a clean bill either.
            foreach (JsonProperty p in d.RootElement.EnumerateObject())
            {
                bool fine = p.Name switch
                {
                    "level" or "findings" => true,
                    "complete" => p.Value.ValueKind == JsonValueKind.True,
                    "provisional" => p.Value.ValueKind == JsonValueKind.False,
                    _ => false,
                };
                if (!fine)
                {
                    Log.Write("safety", $"{id}: safety.json is not a finished verdict (\"{p.Name}\"); read as not checked");
                    return new Kept(null, (level, list), true);  // what it found is kept: see Seen
                }
            }

            return new Kept(null, (level, list), false);
        }
        // a file that cannot be opened, is not JSON, or is JSON of another shape (InvalidOperationException: a list
        // where an object belongs, a number for a word) is no verdict either: the pack reads as not checked
        catch (Exception e) when (e is JsonException or IOException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException)
        {
            Log.Write("safety", $"{id}: unreadable safety.json ({e.Message})");
            return new Kept(null, null, false);
        }
    }

    /// <summary>What is said about a pack with no verdict (never scanned, a result that cannot be read, or a scan that
    /// did not see all of the pack): no verdict is not a clean one.</summary>
    public const string NotChecked = "Not checked for code yet (no finished safety scan for this pack).";

    /// <summary>What is said after the findings of a scan that is no verdict: they are not all there is to know.</summary>
    public const string NotAllSeen = "The safety scan did not see all of this pack (a folder it could not read, or a result that is not final): the rest is not checked for code.";

    /// <summary>Lines for the details panel and the send preview; empty when the pack is clean. A pack that was not
    /// scanned gives no line either, unless <paramref name="orNotChecked"/> asks for the "Not checked" one (the send
    /// preview does; the details panel writes that line itself, and shelf pull refuses such a pack on its own).
    /// A scan that did not see all of the pack gives what it found, as a finished one does, and then says so.</summary>
    public static List<(string Text, bool Blocking)> Lines(Pack pack, bool orNotChecked = false)
    {
        Kept r = Read(pack);
        if (r.Found is not { } s)
        {
            return orNotChecked ? [(NotChecked, false)] : [];
        }

        var lines = new List<(string, bool)>();
        if (s.Level != "ok")
        {
            lines.Add((s.Level == "danger" ? "This pack has files that run code by themselves once in a project (look before you use them):" : "This pack has things to look at before you use it (code that runs once it is built or enabled, a link to a web page, or parts the scan could not look into):", s.Level == "danger"));
            foreach (var g in s.Findings.GroupBy(f => f.Rule).Take(6))
            {
                Finding first = g.First();
                lines.Add(($"  · {g.Key}: {first.Path}{(g.Count() > 1 ? $" (+{g.Count() - 1} more)" : "")}{(first.Detail.Length > 0 ? $" — {first.Detail}" : "")}", false));
            }
        }

        if (r.Unfinished)
        {
            lines.Add((NotAllSeen, false));
        }

        return lines;
    }
}
