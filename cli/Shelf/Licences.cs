// shelf licences: a game project's third-party licences file, made from the list Asset Shelf keeps in the project of
// every asset sent or pulled into it (AssetShelf.provenance.jsonl, one line each; Provenance.Line writes them).
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AssetShelf;

public static class Licences
{
    public const string LogName = "AssetShelf.provenance.jsonl";

    // the first lines of every file this writes: --out only replaces a file that starts with them
    private const string Heading = "# Third-party licences";
    private const string Marker = "<!-- Written by shelf licences (Asset Shelf)";

    private const int NamesKept = 12, LogsRead = 200;

    // How far the search for lists goes. An agent may name any folder as the project: a folder of many projects or one
    // with a network disk in it must not be walked for minutes while every other call waits.
    private const int FoldersSearched = 50_000;
    private static readonly TimeSpan SearchTime = TimeSpan.FromSeconds(30);
    private const long LogMax = 64L << 20;

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>One pack as the project's lists show it. Everything in it is text from a store or a seller.</summary>
    private sealed class Entry
    {
        public string Title = "", Creator = "", Licence = "", Source = "", Site = "", Acquired = "", LicenceSaved = "", FirstSent = "", LastSent = "";

        /// <summary>The credit line; null while no line of the list said whether there is one (lines written before
        /// credit lines were kept).</summary>
        public string? Credit;
        public SortedSet<string> Conditions = new(StringComparer.Ordinal), Via = new(StringComparer.Ordinal), Originals = new(StringComparer.Ordinal);
        public HashSet<string> Seen = new(StringComparer.Ordinal);
        public List<string> Names = [];
        public int Assets;

        public bool CreditAsked => Conditions.Contains("credit-required");
    }

    public static async Task<int> Run(string[] args)
    {
        string project = Option(args, "--project") ?? throw new InvalidOperationException("licences needs --project <folder> (the game project's folder).");
        string? outFile = Option(args, "--out");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(Path.GetFullPath(project))! : project));
        if (!Directory.Exists(root))
        {
            throw new InvalidOperationException($"{root} is not a folder: --project takes the game project's folder.");
        }

        bool home = root == Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (home || root == Path.GetPathRoot(root))
        {
            throw new InvalidOperationException($"{root} is {(home ? "your home folder" : "a whole disk")}, not a game project: --project takes one game project's folder.");
        }

        var notes = new List<string>();
        List<string> logs = Logs(root, notes);
        if (logs.Count == 0)
        {
            throw new InvalidOperationException(notes.Count > 0
                ? $"No {LogName} found in {root}. {notes[0]}"
                : $"No {LogName} in {root}: nothing was pulled into it, and Asset Shelf keeps the list of what it sends only for a project where you said yes to it.");
        }

        var packs = new Dictionary<string, Entry>(StringComparer.Ordinal);
        int lines = 0, unread = 0;
        foreach (string log in logs)
        {
            if (new FileInfo(log).Length > LogMax)
            {
                notes.Add($"{Path.GetRelativePath(root, log)} is over {LogMax >> 20} MB and was not read.");
                continue;
            }

            foreach (string line in File.ReadLines(log))
            {
                if (line.Length == 0)
                {
                    continue;
                }

                if (Add(packs, line))
                {
                    lines++;
                }
                else
                {
                    unread++;
                }
            }
        }

        if (unread > 0)
        {
            notes.Add($"{unread} {(unread == 1 ? "line" : "lines")} of the list could not be read and {(unread == 1 ? "is" : "are")} left out.");
        }

        var list = packs.Values.OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Source, StringComparer.Ordinal).ToList();
        await FillFromLibrary(list, notes);

        string markdown = Markdown(list, logs.Select(l => Path.GetRelativePath(root, l)).ToList());
        foreach (string n in notes)
        {
            Console.Error.WriteLine($"shelf licences: {n}");
        }

        if (outFile is not null)
        {
            outFile = Path.GetFullPath(outFile);
            // a file somebody wrote by hand (a README named by mistake) is never replaced
            if (File.Exists(outFile) && !Ours(outFile))
            {
                throw new InvalidOperationException($"{outFile} is there already and was not written by shelf licences: give another name, or move it away first.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
            await File.WriteAllTextAsync(outFile + ".part", markdown, new UTF8Encoding(false));
            File.Move(outFile + ".part", outFile, true);
        }

        if (args.Contains("--json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                project = root,
                lists = logs.Select(l => Path.GetRelativePath(root, l)),
                lines,
                written = outFile ?? "",
                packs = list.Select(e => new
                {
                    title = e.Title, creator = e.Creator, licence = e.Licence, credit = e.Credit ?? "", creditMissing = CreditMissing(e).Length > 0, conditions = e.Conditions,
                    source = e.Source, site = e.Site, originals = e.Originals, acquired = e.Acquired, licenceSaved = e.LicenceSaved, firstSent = e.FirstSent, lastSent = e.LastSent,
                    assets = e.Assets, names = e.Names, broughtInBy = e.Via,
                }),
                credits = list.Where(e => e.Credit is { Length: > 0 }).Select(e => e.Credit).Distinct(),
                notes,
                markdown,
            }, Pretty));
        }
        else if (outFile is null)
        {
            Console.Write(markdown);
        }
        else
        {
            Console.WriteLine($"{list.Count} {(list.Count == 1 ? "pack" : "packs")} written to {outFile}");
        }

        return 0;
    }

    private static string? Option(string[] args, string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

    private static readonly EnumerationOptions NoLinks = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };

    /// <summary>The folders a game engine fills by itself at the top of its project: big, and never where an asset is
    /// pulled to. Only for a project that is that engine's: elsewhere a folder named library or temp is an ordinary
    /// one, and leaving it out would leave its packs out of the file.</summary>
    private static HashSet<string> Generated(string root)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.EnumerateFiles(root, "*.uproject", NoLinks).Any())
        {
            names.UnionWith(["Intermediate", "Saved", "DerivedDataCache", "Binaries"]);
        }

        if (Directory.Exists(Path.Combine(root, "Assets")) && Directory.Exists(Path.Combine(root, "ProjectSettings")))
        {
            names.UnionWith(["Library", "Temp"]);
        }

        return names;
    }

    /// <summary>The project's lists: its own, and those in the folders inside it that something was pulled into
    /// (shelf pull writes the list where it puts the files). Links are not followed; the name is fixed; folders whose
    /// name starts with a dot are not entered. The search goes level by level, nearest folders first, and stops at
    /// <see cref="LogsRead"/> lists, <see cref="FoldersSearched"/> folders or <see cref="SearchTime"/>: whatever it
    /// did not look at is said in a note, never left out silently.</summary>
    private static List<string> Logs(string root, List<string> notes)
    {
        HashSet<string> generated = Generated(root);
        var found = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(root);
        int folders = 1;
        string? cut = null;
        var watch = Stopwatch.StartNew();
        while (queue.TryDequeue(out string? dir))
        {
            if (watch.Elapsed > SearchTime)
            {
                cut = $"after {SearchTime.TotalSeconds:0} seconds";
                break;
            }

            if (new FileInfo(Path.Combine(dir, LogName)) is { Exists: true, LinkTarget: null })
            {
                if (found.Count == LogsRead)
                {
                    notes.Add($"There are more than {LogsRead} lists in {root}: only the {LogsRead} nearest the project folder were read, so packs may be missing here.");
                    break;
                }

                found.Add(Path.Combine(dir, LogName));
            }

            // no more folders are taken than may still be searched, also from a folder that holds a million; past
            // that number the folders already taken are still looked at, their own folders no more
            int room = FoldersSearched - folders;
            List<string> inside;
            try
            {
                inside = [.. Directory.EnumerateDirectories(dir, "*", NoLinks)
                    .Where(d => Path.GetFileName(d) is var name && !name.StartsWith('.') && name != "node_modules" && !(dir == root && generated.Contains(name)))
                    .Take(room + 1).Order(StringComparer.Ordinal)];
            }
            catch (IOException)
            {
                continue;  // a folder that went away while the search ran
            }

            if (inside.Count > room)
            {
                cut = $"at {FoldersSearched:N0} folders";
            }

            foreach (string d in inside.Take(room))
            {
                queue.Enqueue(d);
                folders++;
            }
        }

        if (cut is not null)
        {
            notes.Add($"The search for lists in {root} was stopped {cut}, before all its folders were looked at: packs pulled into the folders deeper down may be missing here. --project takes one game project's folder.");
        }

        found.Sort(StringComparer.Ordinal);
        return found;
    }

    /// <summary>One line of a list into its pack's entry; false when it is not a line Asset Shelf wrote.</summary>
    private static bool Add(Dictionary<string, Entry> packs, string line)
    {
        if (line.Length > 64 * 1024)
        {
            return false;
        }

        try
        {
            using JsonDocument d = JsonDocument.Parse(line);
            JsonElement r = d.RootElement;
            if (r.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string S(string k, int max = 300) => r.TryGetProperty(k, out JsonElement v) && v.ValueKind == JsonValueKind.String ? Clean(v.GetString()!, max) : "";
            string title = S("pack");
            if (title.Length == 0)
            {
                return false;
            }

            string source = S("source", 500);
            if (!packs.TryGetValue(title + "\n" + source, out Entry? e))
            {
                packs[title + "\n" + source] = e = new Entry { Title = title, Source = source };
            }

            // the newest line wins where lines differ (a licence recorded after the first send)
            e.Creator = Later(e.Creator, S("creator"));
            e.Licence = Later(e.Licence, S("licence"));
            e.Site = Later(e.Site, S("site"));
            e.Acquired = Later(e.Acquired, Day(S("acquired")));
            e.LicenceSaved = Later(e.LicenceSaved, Day(S("licenceSaved")));
            if (r.TryGetProperty("credit", out JsonElement c) && c.ValueKind == JsonValueKind.String)
            {
                e.Credit = Later(e.Credit ?? "", Clean(c.GetString()!, 500));
            }

            if (r.TryGetProperty("conditions", out JsonElement cs) && cs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement x in cs.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Take(20))
                {
                    e.Conditions.Add(Clean(x.GetString()!, 60));
                }
            }

            if (Day(S("sent")) is { Length: > 0 } sent)
            {
                e.FirstSent = e.FirstSent.Length == 0 || string.CompareOrdinal(sent, e.FirstSent) < 0 ? sent : e.FirstSent;
                e.LastSent = string.CompareOrdinal(sent, e.LastSent) > 0 ? sent : e.LastSent;
            }

            if (S("to", 60) is { Length: > 0 } via && e.Via.Count < 12)
            {
                e.Via.Add(via);
            }

            if (S("original", 500) is { Length: > 0 } original && e.Originals.Count < 50)
            {
                e.Originals.Add(original);
            }

            // the same asset sent twice is one asset; past a few thousand a pack's assets are counted without being remembered
            string asset = S("asset", 600) is { Length: > 0 } a ? a : S("name");
            if (e.Seen.Count >= 5000 || e.Seen.Add(asset))
            {
                e.Assets++;
                if (e.Names.Count < NamesKept && S("name") is { Length: > 0 } name)
                {
                    e.Names.Add(name);
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Later(string had, string now) => now.Length > 0 ? now : had;

    /// <summary>A date as yyyy-MM-dd (a store's time stamp is cut to its day); empty when it is not one.</summary>
    private static string Day(string s) =>
        s.Length >= 10 && DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _) ? s[..10] : "";

    private static string Clean(string s, int max) => Untrusted.Text(s, max).Replace('\n', ' ').Replace('\t', ' ').Trim();

    /// <summary>Credit lines and conditions for the packs whose lines were written before those were kept in the list,
    /// from the library when it can be read here. The pack is found by its title and its source page together (as
    /// Provenance.Line wrote them), never by a path: another seller's pack of the same name must not lend its credit
    /// line. A line without a page takes a pack only when one alone has the title. No match leaves the credit open,
    /// which the file says.</summary>
    private static async Task FillFromLibrary(List<Entry> list, List<string> notes)
    {
        if (list.All(e => e.Credit is not null))
        {
            return;
        }

        Library lib;
        try
        {
            lib = await Shelves.LoadAsync();
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or HttpRequestException or TaskCanceledException)
        {
            notes.Add($"Some assets were sent before credit lines were kept in the list, and the library could not be read here ({Clean(e.Message, 200)}): check those packs' licences for a credit line.");
            return;
        }

        foreach (Entry e in list.Where(e => e.Credit is null))
        {
            var same = lib.Packs.Where(p => Clean(p.Title, 300) == e.Title
                && (e.Source.Length == 0 || Clean(p.Provenance?.Source.Url is { Length: > 0 } u ? u : p.Url, 500) == e.Source)).ToList();
            // several packs of one title and page (a pack kept twice) count when they say the same
            if ((e.Source.Length == 0 && same.Count > 1) || same.Select(p => Clean(p.Provenance?.Licence.Credit ?? "", 500)).Distinct().ToList() is not [var credit])
            {
                continue;
            }

            e.Credit = credit;
            foreach (string c in same[0].Provenance?.Licence.Conditions.Take(20) ?? [])
            {
                e.Conditions.Add(Clean(c, 60));
            }
        }
    }

    /// <summary>Why a pack's credit line needs a look, or empty: the licence asks for one and none is recorded, or
    /// nothing says whether it asks.</summary>
    private static string CreditMissing(Entry e) =>
        e.Credit is { Length: > 0 } ? ""
        : e.CreditAsked ? "the licence asks for one, but no credit line is recorded: write one (pack, creator, source page)"
        : e.Credit is null ? "not recorded (sent before credit lines were kept, and the library has no pack with this title and source page): check its licence"
        : "";

    private static string Markdown(List<Entry> list, List<string> logs)
    {
        var b = new StringBuilder();
        b.Append(Heading).Append("\n\n");
        b.Append(Marker).Append($" from {LogName}. Run it again instead of changing this file by hand. -->\n\n");
        b.Append("What this project uses from other people's packs: every pack an asset was sent or pulled from with Asset Shelf, with its licence and where it came from.\n");
        if (list.Count == 0)
        {
            b.Append("\nNothing is recorded yet.\n");
            return b.ToString();
        }

        var credits = list.Where(e => e.Credit is { Length: > 0 }).Select(e => e.Credit!).Distinct(StringComparer.Ordinal).ToList();
        if (credits.Count > 0)
        {
            b.Append("\n## Credits\n\nThe lines these licences ask the game to show:\n\n");
            foreach (string c in credits)
            {
                b.Append($"- {Md(c)}\n");
            }
        }

        if (list.Where(e => CreditMissing(e).Length > 0).Select(e => e.Title).ToList() is { Count: > 0 } open)
        {
            b.Append($"\nCredit still to settle for: {string.Join(", ", open.Select(Md))}.\n");
        }

        b.Append("\n## Packs\n");
        foreach (Entry e in list)
        {
            b.Append($"\n### {Md(e.Title)}\n\n");
            Row(b, "Creator", Md(e.Creator));
            Row(b, "Licence", e.Licence.Length > 0 ? Md(e.Licence) : "not recorded");
            Row(b, "Credit", e.Credit is { Length: > 0 } ? Md(e.Credit) : CreditMissing(e));
            Row(b, "Conditions", Md(string.Join(", ", e.Conditions)));
            Row(b, "Source", e.Source.Length == 0 ? "not recorded" : Link(e.Source) + (e.Site.Length > 0 ? $" ({Md(e.Site)})" : ""));
            Row(b, e.Originals.Count == 1 ? "Original source" : "Original sources", string.Join("; ", e.Originals.Select(o => o == "not recorded" ? o : Link(o))));
            Row(b, "Acquired", e.Acquired);
            Row(b, "Licence text saved", e.LicenceSaved);
            string names = Md(string.Join(", ", e.Names)) + (e.Assets > e.Names.Count && e.Names.Count > 0 ? $" and {e.Assets - e.Names.Count} more" : "");
            string when = e.FirstSent.Length == 0 ? "" : e.FirstSent == e.LastSent ? $", on {e.FirstSent}" : $", from {e.FirstSent} to {e.LastSent}";
            Row(b, "In this project", $"{e.Assets} {(e.Assets == 1 ? "asset" : "assets")}{(names.Length > 0 ? $" ({names})" : "")}{when}{(e.Via.Count > 0 ? $", by {Md(string.Join(", ", e.Via))}" : "")}");
        }

        b.Append($"\nRead from {string.Join(", ", logs.Select(l => $"`{l.Replace('\\', '/').Replace('`', '\'')}`"))}.\n");
        return b.ToString();
    }

    private static void Row(StringBuilder b, string label, string value)
    {
        if (value.Length > 0)
        {
            b.Append($"- {label}: {value}\n");
        }
    }

    /// <summary>Text from a store as plain Markdown text: nothing in it can start a link, a tag, a heading or a table.</summary>
    private static string Md(string s)
    {
        var b = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            if (c is '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '>' or '|' or '#' or '~' or '!')
            {
                b.Append('\\');
            }

            b.Append(c);
        }

        return b.ToString();
    }

    /// <summary>A source page as a link when it is a plain https address; as text otherwise.</summary>
    private static string Link(string url) =>
        Provenance.IsWebLink(url) && !url.Any(c => char.IsWhiteSpace(c) || c is '<' or '>' or '`' or '\\') ? $"<{url}>" : Md(url);

    private static bool Ours(string file)
    {
        try
        {
            using var r = new StreamReader(file);
            char[] head = new char[400];
            string start = new(head, 0, r.ReadBlock(head, 0, head.Length));
            return start.StartsWith(Heading, StringComparison.Ordinal) && start.Contains(Marker, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
