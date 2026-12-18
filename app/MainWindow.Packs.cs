using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AssetShelf.Look;

namespace AssetShelf;

/// <summary>What is done to one pack: "Check this pack" and "Verify files" on its page, adding your own folder or
/// archive as a pack (File menu, a drop onto the window, the library's inbox folder), and finishing a removal that
/// left files behind.</summary>
public sealed partial class MainWindow
{
    private const string AddPackEntry = "Add a folder or archive…";
    private const string AddInboxEntry = "Add what is in the inbox folder";
    private static readonly string[] PackArchives = [".zip", ".7z", ".rar"];
    private bool _packDropWired;

    /// <summary>Called when a library is in use: who may change it gets the pack actions that write into it, and
    /// what a sync that was cut off left undone to its packs is made up for.</summary>
    private void UsePackActions()
    {
        foreach (MenuItem mi in ((MenuFlyout)_fileMenu.Flyout!).Items.OfType<MenuItem>().Where(m => m.Header is AddPackEntry or AddInboxEntry))
        {
            mi.IsVisible = _canIndex;
        }

        _packsView.Check = _canIndex ? p => _ = CheckPackAsync(p) : null;
        _packsView.Verify = _member ? null : p => _ = VerifyPackAsync(p);  // the manifest reader comes with the sync's packages
        if (!_packDropWired)
        {
            _packDropWired = true;
            DragDrop.SetAllowDrop(this, true);
            // files only: any other drag over the window is left as it is
            DragDrop.AddDragOverHandler(this, (_, e) =>
            {
                if (e.DataTransfer.Contains(DataFormat.File))
                {
                    e.DragEffects = _canIndex ? DragDropEffects.Copy : DragDropEffects.None;
                }
            });
            DragDrop.AddDropHandler(this, (_, e) =>
            {
                if (e.DataTransfer.TryGetFiles() is { Length: > 0 } files)
                {
                    e.Handled = true;
                    _ = DroppedAsync([.. files.Select(f => f.TryGetLocalPath()).OfType<string>()]);
                }
            });
        }

        _ = AfterCutOffAsync();  // in MainWindow.Jobs.cs
    }

    private static string PackLine(string line) => line.Length > 9 && line[2] == ':' ? line[9..] : line;  // without the tools' HH:MM:SS

    private static string PackCount(int n) => n == 1 ? "1 pack" : $"{n} packs";

    // ---- check and verify ----

    /// <summary>A pack's "Check this pack": tools/safety_scan.py on that one pack, as index_library.py runs it after
    /// indexing, then the verdict on its page is read again. For packs indexed before the scan existed.</summary>
    private async Task CheckPackAsync(Pack p)
    {
        if (_syncing || !_canIndex)
        {
            _status.Text = _canIndex ? "A sync or an index run is going: check the pack when it is done." : "A shared library is checked by its owner.";
            return;
        }

        string files = Path.Combine(_settings.Packs, p.Id), index = Path.Combine(_settings.Index, p.Id);
        if (!Directory.Exists(files))
        {
            // the scan of a folder that is not there finds nothing, which would read as a clean pack
            _status.Text = $"{p.Title}: its files are not in {_settings.Packs}, so there is nothing to check";
            return;
        }

        // the scan writes the pack's verdict into the index: the library is held like for any other job that changes
        // it, so an index run of another copy of the app (or of a tool) and this scan never write the same file
        if (!await BeginJobAsync("checking a pack", stop: false))
        {
            return;  // someone else is changing the library: the status says who
        }

        try
        {
            Busy(null);
            _status.Text = $"Checking {p.Title} for anything that runs code…";
            int exit;
            using (Log.Time("safety", $"check {p.Id}"))
            {
                // as when indexing: the old verdict must not outlive a scan that fails
                await Task.Run(() => File.Delete(Path.Combine(index, "safety.json")));
                // JobToken: closing the app ends the scan with it (a pack without a verdict shows as not checked)
                exit = await FabSync.RunAsync(_settings, "safety_scan.py", [files, index], _ => { }, cancel: JobToken);
            }

            Safety.Forget(p);
            _packsView.Redraw(p);
            if (_picked is { } item && item.Pack == p)
            {
                ShowDetails(item);
            }

            _status.Text = exit != 0 || Safety.Seen(p) is not { } found ? $"{p.Title} could not be checked (see the debug log): it shows as not checked"
                : Safety.Unfinished(p) ? $"{p.Title}: the scan could not read all of the pack, so it still shows as not checked{(found.Findings.Count > 0 ? "; what it did find is on its page" : "")}"
                : found.Level == "ok" ? $"{p.Title}: checked, nothing in it runs code"
                : $"{p.Title}: checked, {found.Findings.Count} {(found.Findings.Count == 1 ? "thing" : "things")} to look at (on its page)";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _status.Text = $"{p.Title} could not be checked: {e.Message}";
        }
        finally
        {
            EndJob();
        }
    }

    /// <summary>A Fab pack's "Verify files": tools/verify_pack.py compares every file with the manifest the pack was
    /// downloaded from; what it finds stays on the pack's page.</summary>
    private async Task VerifyPackAsync(Pack p)
    {
        // a job like a sync or an index run: it reads every file of the pack, which takes long on a network share,
        // so it has the Stop control and ends with the app. It only reads, so the library is not held.
        if (!await BeginJobAsync(null))
        {
            _status.Text = "A sync or an index run is going: verify the pack when it is done.";
            return;
        }

        try
        {
            if (!await FabSync.ReadyAsync(this, _settings, l => Dispatcher.UIThread.Post(() => _status.Text = $"Verify: {l}")))
            {
                return;
            }

            Busy(null);
            _status.Text = $"Verifying {p.Title}: reading every file…";
            List<string> output;
            int exit;
            using (Log.Time("library", $"verify {p.Id}"))
            {
                (exit, output) = await PackVerify.RunAsync(_settings, p.FilesDir, JobToken);
            }

            if (Stopped)
            {
                // half a comparison says nothing about the pack: no note on its page
                _status.Text = $"{p.Title}: verifying stopped, nothing compared";
                return;
            }

            var (ok, lines) = PackVerify.Report(exit, output);
            _packsView.Note(p, lines, !ok);
            _status.Text = $"{p.Title}: {lines[0]}";
        }
        finally
        {
            EndJob();
        }
    }

    // ---- add your own ----

    private static bool PackAddable(string path) =>
        Directory.Exists(path) || (File.Exists(path) && PackArchives.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));

    /// <summary>File > Add a folder or archive…: asks which, then for the folders or the archives.</summary>
    private async Task AddPickedAsync()
    {
        if (_syncing || !_canIndex)
        {
            _status.Text = _canIndex ? "A sync or an index run is going: add it when that is done." : "A shared library is filled by its owner.";
            return;
        }

        IReadOnlyList<IStorageItem> picked = await new AddPackDialog().ShowDialog<string?>(this) switch
        {
            "folder" => await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "The folder to add as a pack", AllowMultiple = true }),
            "archive" => await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "The archive to add as a pack",
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("PackArchives") { Patterns = [.. PackArchives.Select(a => "*" + a)] }],
            }),
            _ => [],
        };
        List<string> paths = [.. picked.Select(f => f.TryGetLocalPath()).OfType<string>().Where(PackAddable)];
        if (paths.Count > 0)
        {
            await AddPacksAsync(paths);
        }
    }

    /// <summary>Folders or archives dropped onto the window: asked first, a drop can be a slip of the hand.</summary>
    private async Task DroppedAsync(List<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        List<string> take = [.. paths.Where(PackAddable)];
        if (!_canIndex || take.Count == 0)
        {
            _status.Text = _canIndex ? "Drop a folder or an archive (.zip, .7z, .rar) to add it to the library as a pack." : "A shared library is filled by its owner.";
            return;
        }

        string what = take.Count == 1 ? Path.GetFileName(Path.TrimEndingDirectorySeparator(take[0])) : $"these {take.Count} folders and archives";
        if (await Prompt.Confirm(this, "Add to the library", $"Add {what} to the library? {(take.Count == 1 ? "It is copied" : "Each is copied")} into {_settings.Packs} as a pack of its own, then indexed.", "Add"))
        {
            await AddPacksAsync(take);
        }
    }

    /// <summary>tools/add_pack.py copies each folder or archive in as a loose-file pack (or, for the inbox, what lies in
    /// the library's inbox folder), then just those packs are indexed, as after a sync, and the library is read again.</summary>
    private async Task AddPacksAsync(IReadOnlyList<string> sources, bool inbox = false)
    {
        if (_syncing || !_canIndex)
        {
            _status.Text = _canIndex ? "A sync or an index run is going: add it when that is done." : "A shared library is filled by its owner.";
            return;
        }

        // one hold on the library for the copy and the index run after it: both tools pass under it (SHELF_LOCK_PID),
        // and no other writer gets in between the two
        if (!await BeginJobAsync(inbox ? "adding what is in the inbox" : "adding a pack", stop: false))
        {
            return;  // someone else is changing the library: the status says who
        }

        string work = Path.Combine(Path.GetDirectoryName(Sender.Outbox())!, "add");
        string changed = Path.Combine(work, "changed.txt");
        string last = "", fail = "", indexed = "";
        int fails = 0;
        bool indexing = false;
        void Line(string l)
        {
            string t = PackLine(l);
            // add_pack.py's "FAIL <name>: <why>"; the indexer's "FAIL  <pack folder> 12s" is a pack that was added
            if (!indexing && t.StartsWith("FAIL ", StringComparison.Ordinal))
            {
                fail = t[5..];
                fails++;
            }
            else if (t.StartsWith("INDEX LIBRARY DONE", StringComparison.Ordinal))
            {
                indexed = t;
            }
            else if (!t.StartsWith("ADD DONE", StringComparison.Ordinal))
            {
                last = t;
            }

            Dispatcher.UIThread.Post(() => _status.Text = "Adding: " + t);
        }

        try
        {
            Busy(null);
            _status.Text = inbox ? "Adding what is in the inbox folder…" : $"Adding {PackCount(sources.Count)}: copying into the library…";
            Directory.CreateDirectory(work);
            File.Delete(changed);
            int exit;
            using (Log.Time("library", "add packs"))
            {
                string[] args = ["--packs", _settings.Packs, "--index", _settings.Index, "--changed", changed, .. inbox ? ["--inbox"] : (string[])["--", .. sources]];
                // without JobToken: a copy cut off by the app closing would leave half a pack folder behind; left
                // to finish, the pack is whole and File > Index new packs takes it
                exit = await FabSync.RunAsync(_settings, "add_pack.py", args, Line);
            }

            string[] slugs = File.Exists(changed) ? File.ReadAllLines(changed).Where(l => l.Length > 0).ToArray() : [];
            string notAdded = fails == 0 ? "" : $"{fails} not added ({fail})";
            if (slugs.Length == 0)
            {
                // exit 3: another writer holds the library, and the tool's line says who
                _status.Text = exit == 3 ? $"Nothing added, {last}: try again when that is done"
                    : fails > 0 ? $"Nothing added: {fail}" : $"Nothing added: {(last.Length > 0 ? last : "add_pack.py did not run (see the debug log)")}";
                return;
            }

            indexing = true;
            using (Log.Time("library", $"index {slugs.Length} added packs"))
            {
                await FabSync.RunAsync(_settings, "index_library.py", ["--kind", "raw", "--redo", changed, "--order", changed, "--limit", $"{slugs.Length}",
                    "--packs", _settings.Packs, "--index", _settings.Index], Line, "6G", cancel: JobToken);  // an index run can be cut off and started again
            }

            await ReloadAsync();
            // the indexer's last line: INDEX LIBRARY DONE <n> indexed, <m> failed
            string[] w = indexed.Split(' ');
            string names = string.Join(", ", _lib.Packs.Where(p => slugs.Contains(p.Id)).Select(p => p.Title).Take(3)) + (slugs.Length > 3 ? "…" : "");
            _status.Text = (w.Length >= 7 && w[5] == "0" ? $"Added and indexed {PackCount(slugs.Length)}: {names}"
                : $"Added {PackCount(slugs.Length)} ({names}), but not all could be indexed (is Blender installed? see the debug log); File > Index new packs tries again")
                + (notAdded.Length > 0 ? $" · {notAdded}" : "");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _status.Text = $"Adding stopped: {e.Message}";
        }
        finally
        {
            EndJob();
        }
    }

    // ---- removed packs ----

    /// <summary>The Removed packs window's "Delete again": deletes what a removal left of a pack. Answers why it could
    /// not, or null when the folders are gone.</summary>
    private async Task<string?> DeleteLeftAsync(string folder)
    {
        if (_syncing || !_canIndex)
        {
            return _canIndex ? "a sync or an index run is going, try again when it is done" : "a shared library is changed by its owner";
        }

        if (!await BeginJobAsync("removing a pack", stop: false))
        {
            return _status.Text ?? "the library is in use, try again when that is done";  // the status says who holds it
        }

        try
        {
            bool shown = Directory.Exists(Path.Combine(_settings.Index, folder));
            await Task.Run(() => Removed.Finish(_settings, folder));
            Log.Write("library", $"deleted what was left of {folder}");
            if (shown)
            {
                await ReloadAsync();  // its index made it a pack of the library still
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log.Write("library", $"deleting what was left of {folder}: {e.Message}");
            return e.Message;
        }
        finally
        {
            EndJob();
        }
    }
}

/// <summary>Reads what tools/verify_pack.py printed for one pack into the lines shown on the pack's page.</summary>
public static class PackVerify
{
    /// <summary>The lines of output kept: the tool prints its count first and at most ten files of each kind.</summary>
    public const int MaxLines = 200;

    private static readonly Regex Summary = new(@": (\d+) ok, (\d+) missing, (\d+) wrong size(?:, (\d+) wrong hash)?$", RegexOptions.CultureInvariant);

    /// <summary>Runs tools/verify_pack.py on a pack's folder and gives its exit code with what it printed (the first
    /// <see cref="MaxLines"/> lines). The tool reads every file of the pack: when <paramref name="cancel"/> is
    /// cancelled (Stop, or the app closing) it is ended at once with everything it started, so there is no way to
    /// call this without saying what stops it. <paramref name="script"/> is another tool to run in its place (the check's).</summary>
    public static async Task<(int Exit, List<string> Output)> RunAsync(Settings s, string filesDir, CancellationToken cancel, string script = "verify_pack.py")
    {
        var output = new List<string>();
        int exit = await FabSync.RunAsync(s, script, [filesDir], l =>
        {
            lock (output)
            {
                if (output.Count < MaxLines)
                {
                    output.Add(l);
                }
            }
        }, cancel: cancel).ConfigureAwait(false);
        lock (output)
        {
            return (exit, output);
        }
    }

    /// <summary>True and one line when every file matches; else false and the files that differ, with what can be done
    /// about it. A run that printed no count (no manifest reader, a manifest that cannot be read) is not a match.</summary>
    public static (bool Ok, List<string> Lines) Report(int exit, IReadOnlyList<string> output)
    {
        Match m = output.Select(l => Summary.Match(l)).LastOrDefault(x => x.Success) ?? Match.Empty;
        if (!m.Success)
        {
            return (false, [$"The files could not be compared with the manifest{(output.Count > 0 ? $": {output[^1].Trim()}" : "")}", "The debug log (View > Debug log) has the rest."]);
        }

        int N(int g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        int ok = N(1), missing = N(2), size = N(3), hash = N(4), bad = missing + size + hash;
        if (bad == 0 && exit == 0)
        {
            return (true, [$"All {ok:N0} files match the manifest."]);
        }

        var lines = new List<string> { $"{bad:N0} of {ok + bad:N0} files do not match the manifest: {missing:N0} missing, {size:N0} of another size, {hash:N0} changed inside." };
        List<string> files = [.. output.Select(l => l.Trim()).Where(l => l.StartsWith("missing: ", StringComparison.Ordinal) || l.StartsWith("wrong size: ", StringComparison.Ordinal) || l.StartsWith("wrong hash: ", StringComparison.Ordinal))];
        lines.AddRange(files.Select(f => "  · " + f));
        if (files.Count < bad)
        {
            lines.Add($"  … and {bad - files.Count:N0} more (tools/verify_pack.py lists ten of each kind)");
        }

        lines.Add("What to do: File > Sync Fab library… downloads a pack again when Fab has a newer build of it. There is no repair yet for a pack whose build has not changed: until there is, these files stay as they are.");
        return (false, lines);
    }
}

/// <summary>File > Add a folder or archive…: which of the two (the system's picker takes folders or files, not both).
/// Closes with "folder", "archive" or null.</summary>
public sealed class AddPackDialog : Window
{
    public AddPackDialog()
    {
        Title = "Add to the library";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Look.Theme.SurfacePage;
        Button folder = Chrome.TextButton("A folder…", "A folder of models and their textures: copied in as it is.");
        Button archive = Chrome.TextButton("An archive…", "A .zip, .7z or .rar: copied in as it is, and unpacked when it is indexed.");
        Button cancel = Chrome.TextButton("Cancel", "Add nothing.");
        folder.Click += (_, _) => Close("folder");
        archive.Click += (_, _) => Close("archive");
        cancel.Click += (_, _) => Close(null);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close(null);
            }
        };
        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = "Your own models become a pack of the library: the folder or archive is copied in (the original stays where it is), then indexed. Links inside it are left out. You can also drop a folder or an archive onto the window.",
                    FontSize = Look.Theme.Label,
                    Foreground = Look.Theme.TextSecondary,
                    TextWrapping = TextWrapping.Wrap,
                },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, archive, folder } },
            },
        };
    }
}
