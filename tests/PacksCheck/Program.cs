// Checks the parts of the pack actions that need no window: the removed list (an itch.io pack's game id, a removal
// that left files behind and "Delete again"), how the app reads what tools/verify_pack.py prints, and a pack's safety
// verdict as the app keeps it (read again when safety.json changes, taken away when the pack's files are replaced,
// only a finished scan counting as one, and what an unfinished scan did find still shown).
// Run: tests/pack-actions-check.sh (it passes a scratch folder, made empty).
using System.Text.Json;
using System.Text.Json.Nodes;
using AssetShelf;

string d = args[0];
var s = new Settings { Packs = Path.Combine(d, "packs"), Index = Path.Combine(d, "index") };
void Make(string folder, string file, string text)
{
    foreach (string root in new[] { s.Packs, s.Index })
    {
        Directory.CreateDirectory(Path.Combine(root, folder, "sub"));
        File.WriteAllText(Path.Combine(root, folder, "sub", "file.txt"), "x");
    }

    File.WriteAllText(Path.Combine(s.Packs, folder, file), text);
}

bool Gone(string folder) => !Directory.Exists(Path.Combine(s.Packs, folder)) && !Directory.Exists(Path.Combine(s.Index, folder));

// an itch.io pack: its game id goes on the list as itch.json has it (a number), so a renamed game stays out
Make("itch_Someone_Barrels_42", "itch.json", """{"game": 42, "files": {}}""");
Removed.Take(s, "itch_Someone_Barrels_42", "Barrels", "https://someone.itch.io/barrels");
JsonNode row = Removed.Load(s.Packs)["itch_Someone_Barrels_42"]!;
Check(row["game"]!.GetValueKind() == JsonValueKind.Number && row["game"]!.GetValue<int>() == 42, "an itch.io pack's game id is on the list, as a number");
Check(row["title"]!.ToString() == "Barrels" && row["removed"]!.ToString().Length == 10, "with its title and the date");
Check(Gone("itch_Someone_Barrels_42") && !Removed.Left(s, "itch_Someone_Barrels_42"), "its folders are deleted and nothing is left");

// a Fab pack: the listing, and no game
Make("Crates_abc123", "pack.json", """{"listing": "11111111-2222-3333-4444-555555555555"}""");
Removed.Take(s, "Crates_abc123", "Crates", "");
row = Removed.Load(s.Packs)["Crates_abc123"]!;
Check(row["listing"]!.ToString().StartsWith("11111111", StringComparison.Ordinal) && row["game"] is null, "a Fab pack has its listing and no game");

// an itch.json that does not read, or has no id, takes nothing along and does not stop the removal
Make("itch_Broken_1", "itch.json", "{broken");
Removed.Take(s, "itch_Broken_1", "Broken", "");
Check(Removed.Load(s.Packs)["itch_Broken_1"]!["game"] is null && Gone("itch_Broken_1"), "a broken itch.json does not stop a removal");

// a removal that cannot delete everything: the pack is on the list, marked as left, and "Delete again" finishes it
Make("Stuck_1", "pack.json", "{}");
if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
{
    string locked = Path.Combine(s.Packs, "Stuck_1", "sub");
    File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    bool threw = false;
    try
    {
        Removed.Take(s, "Stuck_1", "Stuck", "");
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        threw = true;
    }

    File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    Check(threw && Removed.Load(s.Packs).ContainsKey("Stuck_1") && Removed.Left(s, "Stuck_1"), "a removal that could not delete everything is on the list and marked as left");
}
else
{
    Removed.Take(s, "Stuck_1", "Stuck", "");
    Directory.CreateDirectory(Path.Combine(s.Packs, "Stuck_1", "sub"));
    Check(Removed.Left(s, "Stuck_1"), "a removed pack with a folder still there is marked as left");
}

Removed.Finish(s, "Stuck_1");
Check(Gone("Stuck_1") && !Removed.Left(s, "Stuck_1") && Removed.Load(s.Packs).ContainsKey("Stuck_1"), "Delete again deletes what was left and keeps it on the list");

// Delete again never touches a pack that is not on the list, or a path out of the library
Make("Kept_1", "pack.json", "{}");
foreach (string folder in new[] { "Kept_1", "../packs/Kept_1", "", ".." })
{
    bool refused = false;
    try
    {
        Removed.Finish(s, folder);
    }
    catch (IOException)
    {
        refused = true;
    }

    Check(refused && !Gone("Kept_1") && Removed.Left(s, folder) == (folder == "Kept_1"), $"Delete again refuses \"{folder}\"");
}

// what verify_pack.py prints, as the pack's page shows it
var (ok, lines) = PackVerify.Report(0, ["Crates_abc123: 1204 ok, 0 missing, 0 wrong size, 0 wrong hash"]);
Check(ok && lines.Count == 1 && lines[0].Contains("1,204 files match", StringComparison.Ordinal), "all files match");
List<string> output = ["Crates_abc123: 10 ok, 1 missing, 12 wrong size, 2 wrong hash", "  missing: Content/A.uasset",
    .. Enumerable.Range(0, 10).Select(i => $"  wrong size: Content/B{i}.uasset"), "  wrong hash: Content/C.uasset", "  wrong hash: Content/D.uasset"];
(ok, lines) = PackVerify.Report(1, output);
Check(!ok && lines[0].Contains("15 of 25", StringComparison.Ordinal), "files that differ are counted");
Check(lines.Count(l => l.Contains("wrong size: Content/B", StringComparison.Ordinal)) == 10 && lines.Any(l => l.Contains("missing: Content/A.uasset", StringComparison.Ordinal))
    && lines.Any(l => l.Contains("and 2 more", StringComparison.Ordinal)), "and listed, with how many are not");
Check(lines[^1].Contains("no repair yet", StringComparison.Ordinal) && lines[^1].Contains("Sync Fab library", StringComparison.Ordinal), "with what can be done about it");
(ok, lines) = PackVerify.Report(1, ["Traceback (most recent call last):", "FileNotFoundError: unreal.manifest"]);
Check(!ok && lines[0].Contains("could not be compared", StringComparison.Ordinal) && lines[0].Contains("FileNotFoundError", StringComparison.Ordinal), "a run that could not read the manifest is not a match");
Check(!PackVerify.Report(0, []).Ok && !PackVerify.Report(-1, []).Ok, "nor is a run that printed nothing");
Check(!PackVerify.Report(1, ["Crates_abc123: 5 ok, 0 missing, 0 wrong size, 0 wrong hash"]).Ok, "nor one that counted no fault but failed");

// a pack's safety verdict while the app stays open: what was read is kept only as long as safety.json is what it was
string verdictFile = Path.Combine(s.Index, "Seen_1", "safety.json");
Directory.CreateDirectory(Path.Combine(s.Index, "Seen_1"));
var seen = new Pack { Id = "Seen_1", Title = "Seen", FilesDir = Path.Combine(s.Packs, "Seen_1"), IndexDir = Path.Combine(s.Index, "Seen_1") };
void Verdict(string? json)
{
    if (json is null)
    {
        File.Delete(verdictFile);
    }
    else
    {
        File.WriteAllText(verdictFile, json);
    }
}

Check(Safety.Of(seen) is null && !Safety.Unfinished(seen), "a pack with no scan result is not checked");
Verdict("""{"level":"ok","findings":[],"complete":true}""");
Check(Safety.Of(seen) is { Level: "ok" } && Safety.Lines(seen, orNotChecked: true).Count == 0, "a scan that ran after the pack was looked at is read (an index run, a sync)");
Verdict("""{"level":"danger","complete":true,"findings":[{"level":"danger","rule":"Program","path":"raw/setup.sh","detail":""}]}""");
Check(Safety.Of(seen) is { Level: "danger", Findings.Count: 1 } && Safety.Lines(seen).Any(l => l.Blocking), "a new build that turned danger does not keep the old ok");
Verdict(null);
Check(Safety.Of(seen) is null && Safety.Lines(seen, orNotChecked: true) is [(Safety.NotChecked, false)], "a verdict that was taken away is gone at once");

// only a finished scan is a verdict: one that could not see all of the pack, one marked as not final and one with a
// mark this version does not know all read as not checked, and say that the scan did not see everything
foreach (string half in new[]
{
    """{"level":"review","complete":false,"findings":[{"level":"review","rule":"Folder that could not be read","path":"raw/a","detail":""}]}""",
    """{"level":"ok","complete":false,"findings":[]}""", """{"level":"ok","complete":null,"findings":[]}""", """{"level":"ok","complete":1,"findings":[]}""",
    """{"level":"ok","complete":true,"provisional":true,"findings":[]}""", """{"level":"ok","complete":true,"stage":"before unpacking","findings":[]}""",
})
{
    Verdict(half);
    Check(Safety.Of(seen) is null && Safety.Unfinished(seen) && Safety.Lines(seen, orNotChecked: true) is [.., (Safety.NotAllSeen, false)] && Safety.Lines(seen).All(l => !l.Blocking), $"not a finished verdict: {half}");
}

Check(Safety.Lines(seen) is [(Safety.NotAllSeen, false)], "an unfinished scan that found nothing says only that it did not see everything");
// but what an unfinished scan did find is true of the pack: a program beside a folder that could not be read is still
// named, as a warning that blocks, on the pack's page, in the details and in the send preview (the scan writes this
// very result for such a pack, and for a folder that stays unreadable every scan after it does too)
foreach (string mark in new[] { "\"complete\":false", "\"complete\":true,\"provisional\":true", "\"complete\":true,\"stage\":\"before unpacking\"" })
{
    Verdict($$"""{"level":"danger",{{mark}},"findings":[{"level":"danger","rule":"Executable or library","path":"raw/setup.exe","detail":""},{"level":"review","rule":"Folder that could not be read (not inspected)","path":"raw/locked","detail":"PermissionError"}]}""");
    var shown = Safety.Lines(seen);
    Check(Safety.Of(seen) is null && Safety.Unfinished(seen) && Safety.Seen(seen) is { Level: "danger", Findings.Count: 2 }, $"an unfinished scan that found a program is no verdict, and keeps what it found: {mark}");
    Check(shown is [(_, true), .., (Safety.NotAllSeen, false)] && shown.Any(l => l.Text.Contains("Executable or library: raw/setup.exe", StringComparison.Ordinal))
        && shown.Any(l => l.Text.Contains("raw/locked", StringComparison.Ordinal)) && Safety.Lines(seen, orNotChecked: true).SequenceEqual(shown),
        $"its findings are shown, the program as a warning that blocks, then that the scan did not see everything: {mark}");
}

Verdict("""{"level":"review","complete":false,"findings":[{"level":"review","rule":"Script","path":"raw/tool.py","detail":""}]}""");
Check(Safety.Lines(seen) is [(_, false), var script, (Safety.NotAllSeen, false)] && script.Text.Contains("Script: raw/tool.py", StringComparison.Ordinal), "so are the things to look at that an unfinished scan found");

foreach (string whole in new[] { """{"level":"ok","findings":[]}""", """{"level":"review","complete":true,"provisional":false,"findings":[]}""" })
{
    Verdict(whole);
    Check(Safety.Of(seen) is not null && !Safety.Unfinished(seen) && Safety.Seen(seen) == Safety.Of(seen) && Safety.Lines(seen).All(l => l.Text != Safety.NotAllSeen), $"a finished verdict: {whole}");
}

// a sync replaced a pack's files: its verdict goes, and nothing else does
Directory.CreateDirectory(Path.Combine(s.Index, "Other_2"));
File.WriteAllText(Path.Combine(s.Index, "Other_2", "safety.json"), """{"level":"ok","findings":[]}""");
File.WriteAllText(Path.Combine(s.Index, "safety.json"), "not a pack's");
Safety.Withdraw(s.Index, ["Seen_1", "New_3", "", ".", "..", "../index/Other_2", "Other_2/", Path.Combine(s.Index, "Other_2")]);
Check(!File.Exists(verdictFile) && Safety.Of(seen) is null, "the verdict of a pack whose files were replaced is taken away, and the pack reads as not checked");
Check(File.Exists(Path.Combine(s.Index, "Other_2", "safety.json")) && File.Exists(Path.Combine(s.Index, "safety.json")), "only by a pack's folder name: a path or an empty name takes nothing away");

// more packs than are kept at once: each still reads its own file
for (int i = 0; i < 600; i++)
{
    string dir = Path.Combine(s.Index, $"Many_{i}");
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "safety.json"), i % 2 == 0 ? """{"level":"ok","findings":[]}""" : """{"level":"review","findings":[]}""");
}

Check(Enumerable.Range(0, 600).All(i => Safety.Of(new Pack { Id = $"Many_{i}", Title = "m", FilesDir = "", IndexDir = Path.Combine(s.Index, $"Many_{i}") })?.Level == (i % 2 == 0 ? "ok" : "review"))
    && Enumerable.Range(0, 600).All(i => Safety.Of(new Pack { Id = $"Many_{i}", Title = "m", FilesDir = "", IndexDir = Path.Combine(s.Index, $"Many_{i}") })?.Level == (i % 2 == 0 ? "ok" : "review")),
    "verdicts of more packs than are kept at once are each read from their own file");
Console.WriteLine("all passed");

static void Check(bool ok, string what)
{
    if (!ok)
    {
        Console.Error.WriteLine("FAILED: " + what);
        Environment.Exit(1);
    }

    Console.WriteLine("ok " + what);
}
