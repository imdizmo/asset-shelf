using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AssetShelf.Look;

namespace AssetShelf;

/// <summary>Runs tools/fab_sync.py (Epic sign-in, library comparison, downloads) and tools/index_library.py, each line
/// going to the debug log and to <paramref name="line"/>.</summary>
public static class FabSync
{
    private static int _scopes;

    /// <summary>Runs a tool to its end. When <paramref name="cancel"/> is cancelled, the tool and everything it started
    /// are ended at once (inside the cancelling call), and this returns when they are gone.</summary>
    public static async Task<int> RunAsync(Settings s, string script, IEnumerable<string> args, Action<string> line, string memory = "2G", string? stdin = null,
        CancellationToken cancel = default)
    {
        ProcessStartInfo psi = Run.Capped(memory, false, Run.Python(s), "-I", "-u", Path.Combine(s.Tools, script));
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        // under systemd the tool runs in a scope: with a name of our own, a stop reaches everything in it, also what
        // left the tool's process tree (the indexer starts its helpers in sessions of their own)
        string? scope = null;
        if (cancel.CanBeCanceled && psi.FileName == "systemd-run")
        {
            scope = $"asset-shelf-job-{Environment.ProcessId}-{Environment.TickCount64:x}-{Interlocked.Increment(ref _scopes)}";
            psi.ArgumentList.Insert(0, $"--unit={scope}");
        }

        return await RunAsync(psi, line, stdin, cancel, scope).ConfigureAwait(false);
    }

    /// <summary>A tool's line without the time it starts with ("12:03:44 DOWNLOAD …").</summary>
    public static string Text(string line) => line.Length > 9 && line[2] == ':' && line[8] == ' ' ? line[9..] : line;

    /// <summary>The sync tools' failure report (--failed): the packs that could not be downloaded, each with the
    /// reason. Null when the tool wrote none (an older tool, or a run that was stopped).</summary>
    public static List<(string Pack, string Why)>? Failures(string file)
    {
        try
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllBytes(file));
            return [.. d.RootElement.EnumerateArray().Select(r => (Str(r, "title") is { Length: > 0 } t ? t : Str(r, "slug"), Str(r, "error")))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }

        static string Str(JsonElement r, string k) => r.TryGetProperty(k, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    /// <summary>The pack folders of a plan's new and updated packs, in its order. By folder, not by title: two packs
    /// can carry the same title.</summary>
    public static List<string> PlanFolders(string planFile)
    {
        var folders = new List<string>();
        try
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllBytes(planFile));
            foreach (string k in new[] { "new", "updated" })
            {
                foreach (JsonElement r in d.RootElement.GetProperty(k).EnumerateArray())
                {
                    if (r.GetProperty("slug").GetString() is { Length: > 0 } slug)
                    {
                        folders.Add(slug);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Write("fab", $"plan {planFile}: {e.Message}");
        }

        return folders;
    }

    /// <summary>The pack folders that are downloaded but not indexed yet, one per line, in a job's work folder: a run
    /// that is stopped, or cut off by the app closing, leaves them there and the next run indexes them first.</summary>
    public static string ToIndex(string work) => Path.Combine(work, "to-index.txt");

    private static string MarkFile(string work) => Path.Combine(work, "downloading.json");

    /// <summary>Before a download: notes in the job's work folder what the record of each expected pack holds now
    /// (<paramref name="record"/> is the file a sync tool writes last in a pack's folder: pack.json, itch.json).
    /// <see cref="Arrived"/> tells from it which packs came in, however the run ended.</summary>
    public static void Mark(string work, string packs, string record, IEnumerable<string> folders)
    {
        var before = new JsonObject();
        foreach (string f in folders)
        {
            before[f] = Stamp(Path.Combine(packs, f, record));
        }

        string file = MarkFile(work);
        try
        {
            File.WriteAllText(file + ".part", new JsonObject { ["record"] = record, ["before"] = before }.ToJsonString());
            File.Move(file + ".part", file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("fab", $"{file}: {e.Message}");
        }
    }

    /// <summary>The packs of the last <see cref="Mark"/> that are in place: their record is there and is not what it
    /// was. The tools' lines cannot tell this for the pack that was going when a run was stopped: it is in place
    /// before the next line comes, and the next comparison would find it up to date and never index it. The packs go
    /// on the waiting list and the mark goes, so a run cut off by the app closing is made up for by the next call.
    /// Empty without a mark.</summary>
    public static string[] Arrived(string work, string packs)
    {
        string file = MarkFile(work), waiting = ToIndex(work);
        if (!File.Exists(file))
        {
            return [];
        }

        try
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllBytes(file));
            string record = d.RootElement.GetProperty("record").GetString() ?? "";
            string[] here = [.. d.RootElement.GetProperty("before").EnumerateObject()
                .Where(p => Stamp(Path.Combine(packs, p.Name, record)) is { Length: > 0 } now && now != p.Value.GetString()).Select(p => p.Name)];
            string[] add = [.. here.Except(File.Exists(waiting) ? File.ReadAllLines(waiting).Select(l => l.Trim()) : [])];
            if (add.Length > 0)
            {
                File.AppendAllLines(waiting, add);
            }

            File.Delete(file);
            return here;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Write("fab", $"{file}: {e.Message}");
            return [];
        }
    }

    // what a file holds, to see later whether it was written again; empty when it is not there or cannot be read
    private static string Stamp(string file)
    {
        try
        {
            using FileStream f = File.OpenRead(file);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "";
        }
    }

    /// <summary>After a download: the plan keeps only what is still missing (the packs in <paramref name="arrived"/>
    /// move to its up-to-date list), so the File menu counts just that; with nothing missing the file goes.
    /// Returns how many packs still wait.</summary>
    public static int TrimPlan(string planFile, IReadOnlyCollection<string> arrived)
    {
        try
        {
            DateTime compared = File.GetLastWriteTime(planFile);
            JsonObject plan = JsonNode.Parse(File.ReadAllBytes(planFile))!.AsObject();
            var same = plan["same"] as JsonArray ?? [];
            int waiting = 0;
            foreach (string k in new[] { "new", "updated" })
            {
                var keep = new JsonArray();
                foreach (JsonNode? r in plan[k]?.AsArray() ?? [])
                {
                    bool here = r?["slug"]?.GetValue<string>() is { } slug && arrived.Contains(slug);
                    (here ? same : keep).Add(r?.DeepClone());
                }

                waiting += keep.Count;
                plan[k] = keep;
            }

            if (waiting == 0)
            {
                File.Delete(planFile);
                return 0;
            }

            if (same.Parent is null)
            {
                plan["same"] = same;
            }

            File.WriteAllText(planFile + ".part", plan.ToJsonString());
            File.Move(planFile + ".part", planFile, overwrite: true);
            File.SetLastWriteTime(planFile, compared);  // the menu shows the day of the comparison
            return waiting;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NullReferenceException)
        {
            Log.Write("fab", $"plan {planFile}: {e.Message}");
            return -1;
        }
    }

    /// <summary>True when the sync tools' Python has their packages (legendary-gl, requests). Otherwise asks to set them up
    /// in <see cref="Run.SyncVenv"/> and does it, reporting through <paramref name="line"/>.</summary>
    public static async Task<bool> ReadyAsync(Window owner, Settings s, Action<string> line)
    {
        if (await Quiet(Run.Python(s), "-I", "-c", "import legendary, requests").ConfigureAwait(true) == 0)
        {
            return true;
        }

        if (!await Prompt.Confirm(owner, "Set up sync", $"Fab and itch.io sync need two Python packages, legendary-gl and requests. Download them from PyPI into {Run.SyncVenv}? This is done once. Python 3.11 or later must be installed.", "Set up").ConfigureAwait(true))
        {
            return false;
        }

        string py = Run.VenvPython(Run.SyncVenv);
        line("setting up Python packages…");
        if (await Quiet(Run.BasePython, "-m", "venv", Run.SyncVenv).ConfigureAwait(true) != 0
            || await RunAsync(new ProcessStartInfo(py) { ArgumentList = { "-I", "-m", "pip", "install", "-q", "-r", Path.Combine(s.Tools, "requirements.txt") } }, line, null).ConfigureAwait(true) != 0
            || await Quiet(py, "-I", "-c", "import legendary, requests").ConfigureAwait(true) != 0)
        {
            line($"could not set up the Python packages (is Python 3.11+ installed as {Run.BasePython}? see the debug log)");
            return false;
        }

        line("Python packages ready");
        return true;
    }

    private static async Task<int> Quiet(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe);
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        return await RunAsync(psi, _ => { }, null).ConfigureAwait(false);
    }

    private static async Task<int> RunAsync(ProcessStartInfo psi, Action<string> line, string? stdin, CancellationToken cancel = default, string? scope = null)
    {
        if (cancel.IsCancellationRequested)
        {
            return -1;
        }

        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = stdin is not null;
        using Process p = new() { StartInfo = psi };
        void Got(object? _, DataReceivedEventArgs e)
        {
            if (e.Data is { Length: > 0 } l)
            {
                Log.Write("fab", l);
                line(l);
            }
        }

        p.OutputDataReceived += Got;
        p.ErrorDataReceived += Got;
        try
        {
            p.Start();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Log.Write("fab", $"{psi.FileName}: {e.Message}");
            return -1;
        }

        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (stdin is not null)
        {
            await p.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
            p.StandardInput.Close();
        }

        // the stop runs inside Cancel(), so an app that is closing has ended its tools before it is gone
        using CancellationTokenRegistration stop = cancel.Register(() => KillTree(p, scope));
        try
        {
            await p.WaitForExitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // killed above; not for ever, in case something that got away still holds the output open
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await p.WaitForExitAsync(patience.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Log.Write("fab", $"{psi.FileName}: stopped, its output stayed open");
            }
        }

        return p.HasExited ? p.ExitCode : -1;
    }

    private static void KillTree(Process p, string? scope)
    {
        if (scope is not null)
        {
            try
            {
                using Process? k = Process.Start(new ProcessStartInfo("systemctl")
                {
                    ArgumentList = { "--user", "kill", "--signal=SIGKILL", scope + ".scope" },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                k?.WaitForExit(5000);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Log.Write("fab", $"systemctl kill {scope}: {e.Message}");
            }
        }

        try
        {
            p.Kill(entireProcessTree: true);  // without systemd, and whatever the scope did not cover
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException or NotSupportedException)
        {
            Log.Write("fab", $"stop: {e.Message}");
        }
    }
}

/// <summary>What a download run tells line by line: "DOWNLOAD &lt;title&gt;" when a pack starts, "FAIL &lt;title&gt;: &lt;why&gt;"
/// when it could not be fetched, "SYNC DONE …" at the end. A pack is finished when the next one starts (or the run
/// ends) without a FAIL in between. The pack going when a run is cut off is in neither list, though it may be in place
/// already: <see cref="FabSync.Arrived"/> tells that from the disk.</summary>
public sealed class DownloadLines
{
    private readonly object _gate = new();
    private string? _current;

    public List<string> Finished { get; } = [];

    public List<(string Pack, string Why)> Failed { get; } = [];

    /// <summary>The last line: when a run ends early, its reason.</summary>
    public string Last { get; private set; } = "";

    public void Add(string line)
    {
        string t = FabSync.Text(line);
        lock (_gate)  // output and error lines come on two threads
        {
            Last = t;
            if (t.StartsWith("DOWNLOAD ", StringComparison.Ordinal))
            {
                Close();
                _current = t[9..];
            }
            else if (t.StartsWith("FAIL ", StringComparison.Ordinal))
            {
                string rest = t[5..];
                int cut = _current is not null && rest.StartsWith(_current + ": ", StringComparison.Ordinal) ? _current.Length : rest.IndexOf(": ", StringComparison.Ordinal);
                Failed.Add(cut < 0 ? (rest, "") : (rest[..cut], rest[(cut + 2)..]));
                _current = null;
            }
            else if (t.StartsWith("SYNC DONE", StringComparison.Ordinal))
            {
                Close();
            }
        }
    }

    private void Close()
    {
        if (_current is { } c)
        {
            _current = null;
            Finished.Add(c);
        }
    }
}

/// <summary>What tools/index_library.py tells: "DONE  &lt;pack folder&gt; 12s" or "FAIL  &lt;pack folder&gt; 12s" per pack and,
/// as its last line, "INDEX LIBRARY DONE &lt;n&gt; indexed, &lt;m&gt; failed".</summary>
public sealed class IndexLines
{
    private readonly object _gate = new();

    public List<string> Done { get; } = [];

    public List<string> Failed { get; } = [];

    /// <summary>The run's own count; null when it did not reach its end.</summary>
    public (int Indexed, int Failed)? Total { get; private set; }

    public string Last { get; private set; } = "";

    public void Add(string line)
    {
        string t = FabSync.Text(line);
        lock (_gate)
        {
            Last = t;
            string[] w = t.Split(' ');
            if (t.StartsWith("INDEX LIBRARY DONE ", StringComparison.Ordinal) && w.Length >= 7 && int.TryParse(w[3], out int n) && int.TryParse(w[5], out int m))
            {
                Total = (n, m);
            }
            else if ((t.StartsWith("DONE  ", StringComparison.Ordinal) || t.StartsWith("FAIL  ", StringComparison.Ordinal)) && t.LastIndexOf(' ') is > 6 and int end)
            {
                (t[0] == 'D' ? Done : Failed).Add(t[6..end]);  // without the seconds at the end
            }
        }
    }

    /// <summary>The packs of <paramref name="asked"/> that a later run has to index again: the ones that failed and,
    /// after a run that did not reach its end (<paramref name="early"/>), every one that is not done. A pack a whole
    /// run passed over holds nothing the indexer reads: not asked for ever.</summary>
    public string[] Again(IEnumerable<string> asked, bool early)
    {
        lock (_gate)
        {
            return [.. asked.Where(n => !Done.Contains(n) && (early || Failed.Contains(n)))];
        }
    }
}

/// <summary>The packs a sync or an index run could not finish, each with the reason.</summary>
public sealed class JobFailures : Window
{
    public JobFailures(string job, IReadOnlyList<(string Pack, string Why)> rows)
    {
        Title = $"{job}: not finished";
        Width = 620;
        Height = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Look.Theme.SurfacePage;
        var list = new StackPanel { Spacing = 8 };
        foreach (var (pack, why) in rows)
        {
            list.Children.Add(new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = pack, FontSize = Look.Theme.Label, Foreground = Look.Theme.TextPrimary, TextWrapping = TextWrapping.Wrap },
                    new SelectableTextBlock { Text = why, FontSize = Look.Theme.Label, Foreground = Look.Theme.TextSecondary, TextWrapping = TextWrapping.Wrap },
                },
            });
        }

        var head = new TextBlock
        {
            Text = $"{rows.Count} {(rows.Count == 1 ? "pack was not finished. Starting the job again tries it" : "packs were not finished. Starting the job again tries them")} again, unless a line here says otherwise.",
            FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Look.Theme.TextPrimary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16),
        };
        Button close = Chrome.TextButton("Close", "Close this list.");
        close.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 8, 16, 16), Children = { close } };
        var dock = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(head);
        dock.Children.Add(buttons);
        dock.Children.Add(new Border { Margin = new Thickness(16, 0), BorderBrush = Look.Theme.BorderSubtle, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(Look.Theme.Radius2), Child = new ScrollViewer { Content = list, Padding = new Thickness(8) } });
        Content = dock;
    }
}

/// <summary>What a sync would download (new and updated packs), and the question whether to.</summary>
public sealed class SyncPreview : Window
{
    public static Task<bool> Ask(Window owner, string planFile, string source = "Fab") => new SyncPreview(planFile, source).ShowDialog<bool>(owner);

    private SyncPreview(string planFile, string source)
    {
        Title = $"Sync the {source} library";
        Width = 620;
        Height = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Look.Theme.SurfacePage;
        using JsonDocument d = JsonDocument.Parse(File.ReadAllBytes(planFile));
        List<(string Title, string Note)> Rows(string k) => d.RootElement.TryGetProperty(k, out JsonElement a)
            ? [.. a.EnumerateArray().Select(r => (r.GetProperty("title").GetString() ?? "", k == "updated" ? $"{r.GetProperty("had").GetString()} → {r.GetProperty("build").GetString()}" : ""))] : [];
        var fresh = Rows("new");
        var updated = Rows("updated");
        int same = d.RootElement.GetProperty("same").GetArrayLength();
        int newer = d.RootElement.GetProperty("newer_engine").GetArrayLength();
        var body = new StackPanel { Spacing = 6, Margin = new Thickness(16) };
        body.Children.Add(new TextBlock { Text = $"{fresh.Count} new, {updated.Count} updated, {same} up to date", FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Look.Theme.TextPrimary });
        if (newer > 0)
        {
            body.Children.Add(new TextBlock { Text = $"{newer} packs also have a build for a newer Unreal; they are not downloaded by a sync.", FontSize = Look.Theme.Label, Foreground = Look.Theme.TextTertiary, TextWrapping = TextWrapping.Wrap });
        }

        var list = new StackPanel { Spacing = 2 };
        foreach (var (t, _) in fresh)
        {
            list.Children.Add(new TextBlock { Text = "new  " + t, FontSize = Look.Theme.Label, Foreground = Look.Theme.TextPrimary });
        }

        foreach (var (t, n) in updated)
        {
            list.Children.Add(new TextBlock { Text = $"updated  {t}   {n}", FontSize = Look.Theme.Label, Foreground = Look.Theme.TextSecondary, TextWrapping = TextWrapping.Wrap });
        }

        int count = fresh.Count + updated.Count;
        Button cancel = Chrome.TextButton(count == 0 ? "Close" : "Not now", "Download nothing.");
        cancel.Click += (_, _) => Close(false);
        Button go = Chrome.PrimaryButton("download", $"Download {count}", "Download these packs, check every file, then index them.");
        go.IsVisible = count > 0;
        go.Click += (_, _) => Close(true);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 8, 16, 16), Children = { cancel, go } };
        var dock = new DockPanel();
        DockPanel.SetDock(body, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(body);
        dock.Children.Add(buttons);
        dock.Children.Add(new Border { Margin = new Thickness(16, 0), BorderBrush = Look.Theme.BorderSubtle, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(Look.Theme.Radius2), Child = new ScrollViewer { Content = list, Padding = new Thickness(8) } });
        Content = dock;
    }
}
