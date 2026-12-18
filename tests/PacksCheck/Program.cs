// Checks the parts of the pack actions that need no window: the removed list (an itch.io pack's game id, a removal
// that left files behind and "Delete again") and how the app reads what tools/verify_pack.py prints.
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
