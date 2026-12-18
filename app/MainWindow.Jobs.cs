using Avalonia.Controls;
using Avalonia.Threading;
using AssetShelf.Look;

namespace AssetShelf;

// Library jobs (a sync, an index run, a free-assets download, removing a pack): one at a time, the library held with
// LibraryLock while one changes it, a Stop control in the status line, and a result that says what really happened.
public sealed partial class MainWindow
{
    private CancellationTokenSource? _job;
    private IDisposable? _held;
    private bool _exitHooked;
    private Button? _stopButton;

    // set while a sync downloads: takes away the old verdicts of the packs it has put in place so far. For the app
    // closing in mid-download, when nothing of the job runs after the tool any more.
    private Action? _whenCutOff;

    // beside the progress bar; shown only while a job that can be stopped runs
    private Button _stop => _stopButton ??= MakeStop();

    private CancellationToken JobToken => _job?.Token ?? default;

    /// <summary>Stop was pressed (or the app is closing) during the running job.</summary>
    private bool Stopped => _job is { IsCancellationRequested: true };

    private Button MakeStop()
    {
        Button b = Chrome.TextButton("Stop", "Stop the sync, index run, download or file check that is going. A sync, an index run and a download keep what is finished; starting one again goes on from there.");
        b.IsVisible = false;
        b.Click += (_, _) =>
        {
            if (_job is { IsCancellationRequested: false } job)
            {
                b.IsEnabled = false;
                _status.Text = "Stopping…";
                job.Cancel();  // ends the running tool and everything it started
            }
        };
        return b;
    }

    /// <summary>Starts a library job; false when one is going, or when <paramref name="hold"/> (what the job does,
    /// for whoever finds the library taken) is given and someone else holds the library: the status then says who.
    /// Every true is followed by <see cref="EndJob"/> in a finally.</summary>
    private async Task<bool> BeginJobAsync(string? hold, bool stop = true)
    {
        if (_syncing)
        {
            return false;
        }

        _syncing = true;
        _job = new CancellationTokenSource();
        if (!_exitHooked)
        {
            // closing the window, or the app being told to end: no tool is left running, no lock left behind
            _exitHooked = true;
            Closed += (_, _) => AbandonJob();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => AbandonJob();
        }

        if (hold is not null && !await HoldLibraryAsync(hold))
        {
            EndJob();
            return false;
        }

        _stop.IsEnabled = true;
        _stop.IsVisible = stop;
        return true;
    }

    /// <summary>Takes the library for the running job (the part of it that changes the library); let go by
    /// <see cref="EndJob"/>. False, with the reason in the status, when someone else holds it.</summary>
    private async Task<bool> HoldLibraryAsync(string what)
    {
        string packs = _settings.Packs;
        try
        {
            _held = await Task.Run(() => LibraryLock.Take(packs, what));
            return true;
        }
        catch (LibraryBusyException e)
        {
            _status.Text = e.Holder is { } h ? $"The library is in use ({h}): nothing started. Try again when that is done." : $"Nothing started: {e.Message}.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _status.Text = $"Nothing started: the packs folder {packs} cannot be written ({e.Message}). If the library is on a network share, it may not be mounted.";
        }

        return false;
    }

    private void EndJob()
    {
        _held?.Dispose();
        _held = null;
        _job = null;
        _stop.IsVisible = false;
        _syncing = false;
        Idle();
    }

    private void AbandonJob()
    {
        try
        {
            _job?.Cancel();
        }
        catch (AggregateException e)
        {
            Log.Write("library", $"stopping the job: {e.GetBaseException().Message}");
        }

        // the tool is ended (inside Cancel). The packs it had replaced hold new files: their old verdicts go now, and
        // the packs go on the waiting list, since the app may be gone before the job gets to do either
        try
        {
            Interlocked.Exchange(ref _whenCutOff, null)?.Invoke();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("library", $"after the download was cut off: {e.Message}");
        }

        _held?.Dispose();
    }

    /// <summary>A sync must not fill a folder the library is not in: false (and the status says so) when the packs
    /// folder is missing, and a question first when it holds no pack at all.</summary>
    private async Task<bool> PacksThereAsync(string source)
    {
        string packs = _settings.Packs;
        bool? any = await Task.Run(() => JobFiles.PacksThere(packs));
        if (any is null)
        {
            _status.Text = packs.Length == 0 ? $"{source} sync: no packs folder is set. Nothing downloaded."
                : $"{source} sync: the packs folder {packs} is missing. If your library is on a network share, it may not be mounted. Nothing downloaded.";
            return false;
        }

        if (any.Value || await Prompt.Confirm(this, $"Sync the {source} library", "The packs folder is empty. If your library is on a network share, it may not be mounted. Download into it anyway?", "Download"))
        {
            return true;
        }

        _status.Text = $"{source} sync: nothing downloaded";
        return false;
    }

    private static string[] Lines(string file) => JobFiles.Lines(file);

    /// <summary>Runs a download tool (<paramref name="args"/> without --changed), then indexes what arrived and reloads.
    /// For a sync, <paramref name="expected"/> (the pack folders its plan names) and <paramref name="record"/> (the
    /// file the tool writes last in a pack's folder) tell which packs are in place when the run is cut off, and the
    /// packs that fail to index stay on the waiting list for the next sync.</summary>
    private async Task<Fetched> FetchAndIndexAsync(string work, string script, IReadOnlyList<string> args, string kind, Action<string> status,
        bool report = false, IReadOnlyCollection<string>? expected = null, string record = "pack.json")
    {
        string changed = Path.Combine(work, "changed.txt"), failedFile = Path.Combine(work, "failed.json"), packs = _settings.Packs, index = _settings.Index;
        var r = new Fetched();
        var got = new DownloadLines();
        Busy(null);
        File.Delete(changed);
        File.Delete(failedFile);
        if (expected is not null)
        {
            // first what an earlier run that was cut off left in place (those packs hold new files: the verdict of
            // the old ones goes now, not after the hours this download may take), then the state this run starts from
            await Task.Run(() =>
            {
                Safety.Withdraw(index, FabSync.Arrived(work, packs));
                FabSync.Mark(work, packs, record, expected);
            });
        }

        int exit;
        using (Log.Time("fab", "download"))
        {
            _whenCutOff = expected is null ? null : () => Safety.Withdraw(index, FabSync.Arrived(work, packs));
            // --failed: the tool's own list of what it could not fetch, with the reasons
            exit = await FabSync.RunAsync(_settings, script, [.. args, "--changed", changed, .. report ? new[] { "--failed", failedFile } : []], l =>
            {
                got.Add(l);
                status(l);
            }, cancel: JobToken);
            _whenCutOff = null;  // from here on the job does it itself, below
        }

        // changed.txt is written at the tool's end; without it, the packs that are in place on the disk (also the one
        // that had arrived but was not yet followed by a line), and for a job without a plan what the lines said
        string[] arrived = await Task.Run(() => FabSync.Arrived(work, packs));
        r.Download(exit, Stopped, File.Exists(changed) ? Lines(changed) : null, arrived, expected is not null, got, FabSync.Failures(failedFile));
        await IndexWaitingAsync(r, work, kind, status, sync: expected is not null);
        return r;
    }

    /// <summary>Indexes the packs on the waiting list and the ones <paramref name="r"/> downloaded, then reloads.
    /// After a <paramref name="sync"/> a pack that failed stays on the list: an updated pack keeps its old index, so
    /// nothing but the next sync would index it again. Other jobs bring new packs, which File > Index new packs takes.</summary>
    private async Task IndexWaitingAsync(Fetched r, string work, string kind, Action<string> status, bool sync)
    {
        string waiting = FabSync.ToIndex(work), packs = _settings.Packs, index = _settings.Index;
        // before anything else, also before a stop is looked at: the list is written and the waiting packs' old
        // verdicts are gone, whatever happens to the index run
        string[] all = await Task.Run(() => JobFiles.Waiting(work, packs, index, r.Folders));
        if (all.Length == 0 || r.Stopped)
        {
            return;
        }

        Busy(null);
        var idx = new IndexLines();
        int code;
        using (Log.Time("fab", $"index {all.Length} packs"))
        {
            code = await FabSync.RunAsync(_settings, "index_library.py", ["--kind", kind, "--redo", waiting, "--order", waiting, "--limit", $"{all.Length}",
                "--packs", _settings.Packs, "--index", _settings.Index], l =>
            {
                idx.Add(l);
                status(l);
            }, "6G", cancel: JobToken);
        }

        string[] again = r.Index(all, idx, code, Stopped, sync, IndexLog);
        if (again.Length > 0)
        {
            File.WriteAllLines(waiting, again);
        }
        else
        {
            File.Delete(waiting);
        }

        if (idx.Done.Count > 0)
        {
            await ReloadAsync();
        }
    }

    // where tools/index_library.py keeps each pack's log
    private static string IndexLog(string pack) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "asset-shelf", "logs", pack + ".log");

    private void ShowFailures(string job, Fetched? r)
    {
        if (r is { Failed.Count: > 0 })
        {
            new JobFailures(job, r.Failed).Show(this);
        }
    }
}

/// <summary>What a download with the index run after it did. The counting is here, apart from the window, as plain
/// functions of what the tools said and left on the disk, so tests/JobsCheck can run it.</summary>
public sealed class Fetched
{
    public string[] Folders = [];                       // the pack folders this run downloaded
    public int Downloaded, FailedDownloads, Indexed, FailedIndex;
    public List<(string Pack, string Why)> Failed = [];  // for the window that lists them
    public bool Stopped;
    public string? Ended;                               // why the run could not happen or ended before its end

    /// <summary>"Fab sync: 3 packs downloaded, 1 failed to download, 3 indexed, 0 failed to index".</summary>
    public string Told(string job)
    {
        var parts = new List<string> { $"{Downloaded} {(Downloaded == 1 ? "pack" : "packs")} downloaded" };
        if (Failed.Count > 0)
        {
            parts.Add($"{FailedDownloads} failed to download");
        }

        parts.Add($"{Indexed} indexed");
        if (Failed.Count > 0)
        {
            parts.Add($"{FailedIndex} failed to index");
        }

        string did = string.Join(", ", parts);
        return Stopped ? $"{job} stopped: {did}. What is finished is kept; start it again to go on from there."
            : Ended is null ? $"{job}: {did}"
            : Downloaded + Indexed + Failed.Count == 0 ? $"{job} did not run: {Ended}"
            : $"{job} ended early ({Ended}): {did}. Start it again to go on from there.";
    }

    /// <summary>The download's part, once the tool has ended with <paramref name="exit"/>. <paramref name="changed"/>
    /// is the tool's own list of the pack folders it brought (written at its end: null when it did not get there),
    /// <paramref name="arrived"/> the packs of the plan that are in place on the disk, <paramref name="planned"/>
    /// whether the job had a plan (a sync; without one only the lines in <paramref name="got"/> tell what came), and
    /// <paramref name="report"/> the tool's own list of what it could not fetch (null: none written, the lines say).</summary>
    public void Download(int exit, bool stopped, string[]? changed, string[] arrived, bool planned, DownloadLines got, List<(string Pack, string Why)>? report)
    {
        Stopped = stopped;
        Folders = changed ?? arrived;
        Downloaded = changed is not null || planned ? Folders.Length : got.Finished.Count;
        foreach (var (pack, why) in report ?? got.Failed)
        {
            FailedDownloads++;
            Failed.Add((pack, $"Not downloaded: {(why.Length > 0 ? why : "see the debug log")}"));
        }

        if (!Stopped && exit != 0)
        {
            // code 3: the tool found the library taken, and its line says by whom
            Ended = got.Last.Length > 0 ? got.Last : exit == 3 ? "the library is in use" : $"the tool ended with code {exit}";
        }
    }

    /// <summary>The index run's part, once tools/index_library.py has ended with <paramref name="code"/> on the packs in
    /// <paramref name="all"/>. Returns the packs that stay on the waiting list: after a <paramref name="sync"/> the
    /// ones that failed (and, after a run that did not reach its end, every one that is not done); after another job
    /// only what a cut-off run did not get to. <paramref name="log"/> gives where a pack's index log is.</summary>
    public string[] Index(IReadOnlyList<string> all, IndexLines idx, int code, bool stopped, bool sync, Func<string, string> log)
    {
        Stopped = stopped;
        Indexed = idx.Done.Count;
        bool early = Stopped || code != 0 || idx.Total is null;
        string[] left = [.. all.Except(idx.Done).Except(idx.Failed)], again = sync ? idx.Again(all, early) : early ? left : [];
        if (early && !Stopped)
        {
            Ended ??= code == 3 && idx.Last.Length > 0 ? idx.Last : "the index run ended early, see the debug log";
        }

        // a pack the finished run passed over has nothing in it the indexer reads: listed, not tried for ever
        foreach (string n in early ? idx.Failed : [.. idx.Failed, .. left])
        {
            FailedIndex++;
            Failed.Add((n, !idx.Failed.Contains(n) ? "Not indexed, and not tried again: the indexer found no unreal/Content or raw folder in it that it reads"
                : $"Not indexed: its log is {log(n)}{(sync ? "" : ". File > Index new packs tries it again.")}"));
        }

        return again;
    }
}

/// <summary>The files and folders a library job goes by, read and written without the window (tests/JobsCheck).</summary>
public static class JobFiles
{
    /// <summary>A list file's lines, without the empty ones; none when the file is not there.</summary>
    public static string[] Lines(string file) => File.Exists(file) ? [.. File.ReadAllLines(file).Select(l => l.Trim()).Where(l => l.Length > 0)] : [];

    /// <summary>Whether the packs folder holds a pack: null when the folder is missing, not set or cannot be listed
    /// (a network share that is not mounted), false when it is there and empty.</summary>
    public static bool? PacksThere(string packs)
    {
        try
        {
            return Directory.Exists(packs) ? Directory.EnumerateDirectories(packs).Any() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("library", $"{packs}: {e.Message}");
            return null;
        }
    }

    /// <summary>The packs that wait to be indexed: the list in the job's <paramref name="work"/> folder and the pack
    /// <paramref name="folders"/> a download just brought, each once, written back to the list (no list when nothing
    /// waits). A folder that is gone meanwhile is left out: it would make the indexer take another pack in its place
    /// (--limit). A waiting pack holds files no scan has seen, a new build over the old one or a pack that is new:
    /// the verdict in the <paramref name="index"/> folder is taken away here, at once, so the old files' "ok" is not
    /// shown (or pulled under) until the index run has scanned the new ones, however long that takes.</summary>
    public static string[] Waiting(string work, string packs, string index, IEnumerable<string> folders)
    {
        string waiting = FabSync.ToIndex(work);
        string[] all = [.. Lines(waiting).Concat(folders).Distinct().Where(n => Directory.Exists(Path.Combine(packs, n)))];
        if (all.Length == 0)
        {
            File.Delete(waiting);
            return all;
        }

        File.WriteAllLines(waiting, all);
        Safety.Withdraw(index, all);
        return all;
    }
}
