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

    // beside the progress bar; shown only while a job that can be stopped runs
    private Button _stop => _stopButton ??= MakeStop();

    private CancellationToken JobToken => _job?.Token ?? default;

    /// <summary>Stop was pressed (or the app is closing) during the running job.</summary>
    private bool Stopped => _job is { IsCancellationRequested: true };

    private Button MakeStop()
    {
        Button b = Chrome.TextButton("Stop", "Stop the sync, index run or download that is going. What is finished is kept; starting it again goes on from there.");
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

        _held?.Dispose();
    }

    /// <summary>A sync must not fill a folder the library is not in: false (and the status says so) when the packs
    /// folder is missing, and a question first when it holds no pack at all.</summary>
    private async Task<bool> PacksThereAsync(string source)
    {
        string packs = _settings.Packs;
        bool? any;
        try
        {
            any = await Task.Run(() => Directory.Exists(packs) ? Directory.EnumerateDirectories(packs).Any() : (bool?)null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("library", $"{packs}: {e.Message}");
            any = null;
        }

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

    /// <summary>What a download with the index run after it did.</summary>
    private sealed class Fetched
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
    }

    private static string[] Lines(string file) => File.Exists(file) ? [.. File.ReadAllLines(file).Select(l => l.Trim()).Where(l => l.Length > 0)] : [];

    /// <summary>Runs a download tool (<paramref name="args"/> without --changed), then indexes what arrived and reloads.
    /// For a sync, <paramref name="expected"/> (the pack folders its plan names) and <paramref name="record"/> (the
    /// file the tool writes last in a pack's folder) tell which packs are in place when the run is cut off, and the
    /// packs that fail to index stay on the waiting list for the next sync.</summary>
    private async Task<Fetched> FetchAndIndexAsync(string work, string script, IReadOnlyList<string> args, string kind, Action<string> status,
        bool report = false, IReadOnlyCollection<string>? expected = null, string record = "pack.json")
    {
        string changed = Path.Combine(work, "changed.txt"), failedFile = Path.Combine(work, "failed.json"), packs = _settings.Packs;
        var r = new Fetched();
        var got = new DownloadLines();
        Busy(null);
        File.Delete(changed);
        File.Delete(failedFile);
        if (expected is not null)
        {
            // first what an earlier run that was cut off left in place, then the state this run starts from
            await Task.Run(() =>
            {
                FabSync.Arrived(work, packs);
                FabSync.Mark(work, packs, record, expected);
            });
        }

        int exit;
        using (Log.Time("fab", "download"))
        {
            // --failed: the tool's own list of what it could not fetch, with the reasons
            exit = await FabSync.RunAsync(_settings, script, [.. args, "--changed", changed, .. report ? new[] { "--failed", failedFile } : []], l =>
            {
                got.Add(l);
                status(l);
            }, cancel: JobToken);
        }

        r.Stopped = Stopped;
        // changed.txt is written at the tool's end; without it, the packs that are in place on the disk (also the one
        // that had arrived but was not yet followed by a line), and for a job without a plan what the lines said
        bool whole = File.Exists(changed);
        string[] arrived = await Task.Run(() => FabSync.Arrived(work, packs));
        r.Folders = whole ? Lines(changed) : arrived;
        r.Downloaded = whole || expected is not null ? r.Folders.Length : got.Finished.Count;
        foreach (var (pack, why) in FabSync.Failures(failedFile) ?? got.Failed)
        {
            r.FailedDownloads++;
            r.Failed.Add((pack, $"Not downloaded: {(why.Length > 0 ? why : "see the debug log")}"));
        }

        if (!r.Stopped && exit != 0)
        {
            // code 3: the tool found the library taken, and its line says by whom
            r.Ended = got.Last.Length > 0 ? got.Last : exit == 3 ? "the library is in use" : $"the tool ended with code {exit}";
        }

        await IndexWaitingAsync(r, work, kind, status, sync: expected is not null);
        return r;
    }

    /// <summary>Indexes the packs on the waiting list and the ones <paramref name="r"/> downloaded, then reloads.
    /// After a <paramref name="sync"/> a pack that failed stays on the list: an updated pack keeps its old index, so
    /// nothing but the next sync would index it again. Other jobs bring new packs, which File > Index new packs takes.</summary>
    private async Task IndexWaitingAsync(Fetched r, string work, string kind, Action<string> status, bool sync)
    {
        string waiting = FabSync.ToIndex(work), packs = _settings.Packs;
        // a folder that is gone meanwhile would make the indexer take another pack in its place (--limit)
        string[] all = await Task.Run(() => Lines(waiting).Concat(r.Folders).Distinct().Where(n => Directory.Exists(Path.Combine(packs, n))).ToArray());
        if (all.Length == 0)
        {
            File.Delete(waiting);
            return;
        }

        File.WriteAllLines(waiting, all);
        if (r.Stopped)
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

        r.Stopped = Stopped;
        r.Indexed = idx.Done.Count;
        bool early = r.Stopped || code != 0 || idx.Total is null;
        string[] left = [.. all.Except(idx.Done).Except(idx.Failed)], again = sync ? idx.Again(all, early) : early ? left : [];
        if (early && !r.Stopped)
        {
            r.Ended ??= code == 3 && idx.Last.Length > 0 ? idx.Last : "the index run ended early, see the debug log";
        }

        // a pack the finished run passed over has nothing in it the indexer reads: listed, not tried for ever
        foreach (string n in early ? idx.Failed : [.. idx.Failed, .. left])
        {
            r.FailedIndex++;
            r.Failed.Add((n, !idx.Failed.Contains(n) ? "Not indexed, and not tried again: the indexer found no unreal/Content or raw folder in it that it reads"
                : $"Not indexed: its log is {IndexLog(n)}{(sync ? "" : ". File > Index new packs tries it again.")}"));
        }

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
