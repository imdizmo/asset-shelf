using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AssetShelf.Look;

namespace AssetShelf;

/// <summary>Send to Godot (the split Send button's fifth target, File > Godot project…) and Find similar (the details
/// pane's button: the grid shows the assets whose pictures are nearest to the picked one's, by the shelf-meaning add-on).</summary>
public sealed partial class MainWindow
{
    // ---- Send to Godot ----

    private readonly Button _toGodot = Chrome.IconTextButton("shapes", "Send to Godot", "Turn the picked meshes into .glb files in the Godot project (assets/asset_shelf/<pack>/); Godot imports them when its editor next gets the focus.");

    private async Task<bool> PickGodotAsync()
    {
        IReadOnlyList<IStorageFolder> f = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "The Godot project's folder (holds project.godot)" });
        if (f.Count == 0 || f[0].TryGetLocalPath() is not { } path)
        {
            return false;
        }

        if (!GodotSender.IsProject(path))
        {
            _status.Text = $"{path} has no project.godot: not a Godot project";
            return false;
        }

        _settings.GodotProject = path;
        _settings.Save();
        _status.Text = $"Godot project: {Path.GetFileName(path.TrimEnd('/', '\\'))} (assets go into {GodotSender.Folder}/<pack>/)";
        return true;
    }

    private async Task SendToGodotAsync()
    {
        List<Item> targets = [.. Targets().Where(t => t.Raw || t.Kind == "Mesh").Take(GroundworkSender.MaxFiles)];
        if (targets.Count == 0)
        {
            _status.Text = "Send to Godot takes meshes";
            return;
        }

        // a project that was moved or deleted since it was picked is asked for again
        if (!GodotSender.IsProject(_settings.GodotProject) && !await PickGodotAsync())
        {
            return;
        }

        if (!await FetchAsync(targets))
        {
            return;
        }

        string project = _settings.GodotProject;
        string blenderDir = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_settings.Tools))!, "blender");
        _toGodot.IsEnabled = false;
        Busy(targets.Count > 1 ? 0 : null);
        var sent = new List<Item>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);  // two picked assets of one name do not share a file
        string last = "";
        int done = 0;
        try
        {
            foreach (Item item in targets)
            {
                string of = targets.Count > 1 ? $" ({done + 1} of {targets.Count})" : "";
                GroundworkSender.Part part;
                if (item.Raw)
                {
                    var (file, tex) = RawFile(item);
                    part = new(item, [file], tex, false);
                }
                else
                {
                    _status.Text = $"{item.Name}: exporting through Unreal{of}…";
                    var (dir, models) = await Sender.ExportAsync(item, _settings, UnrealEngine);
                    part = new(item, models, dir, true);
                }

                // A file name is cut at 80 characters. What tells two assets apart sits at the end (a hash-named asset is
                // called by its pack's title plus the hash's start; a second asset of one name gets a number): keep the end.
                string model = GroundworkSender.Model(item);
                string first = GodotSender.Safe(model.Length > 80 ? model[..72] + model[^8..] : model), name = first;
                for (int n = 2; !used.Add($"{item.Pack.Id}/{name}"); n++)
                {
                    name = $"{first[..Math.Min(first.Length, 72)]}_{n}";
                }

                _status.Text = $"{item.Name}: to .glb for Godot{of}…";
                var (placed, written) = await GodotSender.SendAsync(part, name, _settings, blenderDir);
                string res = GodotSender.ResPath(project, placed);
                last = written ? $"{item.Name}: in Godot at {res}" : $"{item.Name}: {res} is already in the Godot project, left as it is";
                Log.Write("godot", last);
                if (written)
                {
                    sent.Add(item);
                }

                done++;
                if (targets.Count > 1)
                {
                    Busy((double)done / targets.Count);
                }
            }

            int kept = targets.Count - sent.Count;
            _status.Text = targets.Count == 1 ? last
                : $"{sent.Count} assets sent to Godot ({Path.GetFileName(project.TrimEnd('/', '\\'))}){(kept > 0 ? $", {kept} already there and left as they are" : "")}";
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _status.Text = sent.Count > 0 ? $"Godot: {sent.Count} sent, then: {e.Message}" : $"Godot: {e.Message}";
        }
        finally
        {
            Idle();
            _toGodot.IsEnabled = true;
        }

        // the list of what the project uses gets what really went in, also when a later asset of the send failed
        await RecordSentAsync(sent, project, "Godot");
    }

    // ---- Find similar ----

    /// <summary>One answer of the add-on: the assets nearest to <see cref="Of"/>, nearest first.</summary>
    private sealed class SimilarSet(string key, Item of, List<Item> hits, Library lib, string? kindBefore)
    {
        public string Key => key;

        public Item Of => of;

        public List<Item> Hits => hits;

        /// <summary>The kind tab that was open before, put back when the chip closes the similar grid.</summary>
        public string? KindBefore => kindBefore;

        /// <summary>The library the assets belong to, not kept alive by this: after a reload the answer is dropped.</summary>
        public WeakReference<Library> Lib { get; } = new(lib);

        /// <summary>The filters as they stood when it was first shown: changing any of them goes back to the usual grid.</summary>
        public string? Filters { get; set; }
    }

    private const int SimilarLimit = 200;  // how many near assets the grid shows
    private const int SimilarKept = 8;     // answers kept for back and forward
    private readonly List<SimilarSet> _similarSets = [];
    private SimilarSet? _similar;
    private int _similarCount;
    private bool _findingSimilar;

    /// <summary>The similar grid being shown, or null; an answer from before a reload is dropped here.</summary>
    private SimilarSet? SimilarNow()
    {
        if (_similar is { } s && !(s.Lib.TryGetTarget(out Library? lib) && ReferenceEquals(lib, _lib)))
        {
            _similar = null;
            _similarSets.Clear();
        }

        return _similar;
    }

    /// <summary>Part of a place in the back and forward history (NarrowKey): which similar grid was open, if any.</summary>
    private string? SimilarKey => SimilarNow()?.Key;

    /// <summary>Back or forward to a place: its similar grid again when its answer is still kept, else the usual grid.</summary>
    private void SetSimilar(string? key)
    {
        _similar = key is null ? null : _similarSets.FirstOrDefault(s => s.Key == key);
        if (_similar is { } s)
        {
            s.Filters = null;  // the place's own filters are being put back: noted again at the refresh that follows
        }
    }

    private string SimilarFilters() => string.Join(Sep, _search.Box.Text, string.Join(',', _packOff.Order(StringComparer.Ordinal)),
        string.Join(',', _licenceOff.Order(StringComparer.Ordinal)), string.Join(',', _tagOn.Order(StringComparer.OrdinalIgnoreCase)), _collection,
        _view, _feature, _action, _skeleton, string.Join(',', _fitOn.Order(StringComparer.Ordinal)), string.Join(',', _soundOn.Order(StringComparer.Ordinal)),
        _soundSort, string.Join(',', _originOn.Order(StringComparer.Ordinal)));

    /// <summary>Refresh's first step in the Assets view: true when the grid now shows a similar set (nearest first,
    /// under the kind tabs) and Refresh has nothing left to do. Searching or changing a filter ends it.</summary>
    private bool RefreshSimilar()
    {
        if (SimilarNow() is not { } s)
        {
            return false;
        }

        string filters = SimilarFilters();
        if ((s.Filters ??= filters) != filters)
        {
            _similar = null;
            return false;
        }

        _shown = [.. s.Hits.Where(i => _kind is null || i.Kind == _kind)];
        Dictionary<string, int> perKind = s.Hits.CountBy(i => i.Kind).ToDictionary(k => k.Key, k => k.Value);
        var tabs = new List<UnderlineTab> { MakeTab("All", s.Hits.Count, null, "Every similar asset, the nearest first.") };
        foreach (var (kind, plural) in TabKinds)
        {
            tabs.Add(MakeTab(plural, perKind.GetValueOrDefault(kind), kind, $"Only the similar {plural.ToLowerInvariant()}."));
        }

        _tabs.SetTabs(tabs);
        _activeTags.Children.Clear();
        _activeTags.IsVisible = true;
        string of = GroundworkSender.Title(s.Of);
        _activeTags.Children.Add(Chip($"Similar to {(of.Length > 40 ? of[..40] + "…" : of)}", on: true,
            "Showing the assets across the library that look most like this one, the nearest first; the filters below are not applied. Click to go back to the usual grid (Alt+Left does too).", () =>
            {
                _kind = s.KindBefore;
                _similar = null;
                if (_picked is { } p)
                {
                    ScrollTo(p);
                }
            }));
        FillGrid();
        _counts.Text = $"{_shown.Count:N0} similar shown";
        UpdateProjectButton();
        Record();
        return true;
    }

    /// <summary>The details pane's button, under Open in Blender.</summary>
    private Button SimilarButton(Item item)
    {
        Button b = Chrome.IconTextButton("search", "Find similar", "Show the assets across the library that look most like this one (their pictures are compared by the shelf-meaning add-on, on this computer). Alt+Left goes back.");
        b.HorizontalAlignment = HorizontalAlignment.Stretch;
        b.Margin = new Thickness(10, -4, 10, 10);
        b.Click += async (_, _) => await FindSimilarAsync(item, b);
        return b;
    }

    private async Task FindSimilarAsync(Item item, Button button)
    {
        if (item.Thumb is null)
        {
            _status.Text = $"{item.Name} has no picture, and Find similar compares pictures";
            return;
        }

        if (_findingSimilar)
        {
            return;  // one question at a time: the answer to an earlier click is still on its way
        }

        Library lib = _lib;
        _findingSimilar = true;
        button.IsEnabled = false;
        Busy(null);
        _status.Text = $"{item.Name}: looking for assets that look like it…";
        try
        {
            string addOn = SimilarSearch.AddOn(_settings) ?? throw SimilarSearch.NotInstalled(item);
            List<Item> hits;
            using (var step = Log.Time("similar", $"like {item.Name}"))
            {
                hits = await Task.Run(() => SimilarSearch.LikeAsync(addOn, item, lib.Items, SimilarLimit));
                step.Then($"like {item.Name}: {hits.Count} assets");
            }

            if (!ReferenceEquals(lib, _lib))
            {
                return;  // the library was reloaded meanwhile: the answer names the old one's assets
            }

            if (hits.Count == 0)
            {
                _status.Text = $"shelf-meaning found nothing like {item.Name}";
                return;
            }

            var set = new SimilarSet($"s{++_similarCount}", item, hits, lib, _kind);
            _similarSets.Add(set);
            if (_similarSets.Count > SimilarKept)
            {
                _similarSets.RemoveAt(0);
            }

            _similar = set;
            _kind = null;
            Refresh();
            Dispatcher.UIThread.Post(() =>
            {
                if (_similar == set && _grid.ItemsSource is List<Item[]> { Count: > 0 } rows)
                {
                    _grid.ScrollIntoView(rows[0]);
                }
            }, DispatcherPriority.Background);
            _status.Text = $"{hits.Count} assets most like {item.Name}, the nearest first. Alt+Left goes back.";
        }
        catch (SimilarSearch.Failed e) when (e.Setup)
        {
            _status.Text = $"Find similar: {e.Message}{(e.Command is null ? "" : " " + e.Command)}";
            string text = e.Command is null ? e.Message : $"{e.Message}\n\n{e.Command}";
            if (await Prompt.Confirm(this, "Find similar", text, e.Command is null ? "OK" : "Copy the command") && e.Command is not null && Clipboard is { } cb)
            {
                await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(cb, e.Command);
                _status.Text = $"Copied: {e.Command}";
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            _status.Text = $"Find similar: {e.Message}";
        }
        finally
        {
            Idle();
            button.IsEnabled = true;
            _findingSimilar = false;
        }
    }
}

/// <summary>Find similar's side of the shelf-meaning add-on (addons/ShelfMeaning, installed on its own): finds the
/// program, asks it which assets' pictures are nearest to one asset's, and reads its answer. Asset Shelf itself carries
/// no model; without the add-on, or before it has read a pack's pictures, the user is told what to install or run.</summary>
public static partial class SimilarSearch
{
    /// <summary>The add-on reads the whole library's index like the app does, then one pack's vectors at a time.</summary>
    public const string Memory = "3G";

    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    /// <summary>Why there is no answer. <see cref="Setup"/>: something has to be installed or run first, and
    /// <see cref="Command"/> is the line to run when it can be given word for word.</summary>
    public sealed class Failed(string message, bool setup = false, string? command = null) : InvalidOperationException(message)
    {
        public bool Setup => setup;

        public string? Command => command;
    }

    /// <summary>An asset's id as shelf and shelf-meaning write it: &lt;pack id&gt;/&lt;asset path&gt;.</summary>
    public static string Id(Item i) => $"{i.Pack.Id}/{i.Path}";

    /// <summary>The add-on program: SHELF_MEANING, beside the app, in a checkout its build output, or on the PATH;
    /// null when it is not installed.</summary>
    public static string? AddOn(Settings s)
    {
        string exe = OperatingSystem.IsWindows() ? "shelf-meaning.exe" : "shelf-meaning";
        IEnumerable<string?> places = [Environment.GetEnvironmentVariable("SHELF_MEANING"), Path.Combine(AppContext.BaseDirectory, exe),
            s.Tools.Length > 0 ? Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(s.Tools))!, "addons", "ShelfMeaning", "bin", "Release", "net10.0", exe) : null,
            .. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(d => Path.Combine(d, exe))];
        return places.FirstOrDefault(p => p is { Length: > 0 } && File.Exists(p));
    }

    /// <summary>The line that makes the add-on read a pack's pictures, or null when the pack's id is not plain enough
    /// to hand out as a command (ids are folder names from stores: one with a quote or a $ in it must not be pasted
    /// into a terminal).</summary>
    public static string? EmbedCommand(Pack pack) => PlainRx().IsMatch(pack.Id) ? $"shelf-meaning embed --pack {pack.Id}" : null;

    [GeneratedRegex(@"^[A-Za-z0-9_.][A-Za-z0-9_.-]*$")]
    private static partial Regex PlainRx();

    private static string Embed(Item item) => EmbedCommand(item.Pack) is null
        ? " Run \"shelf-meaning embed --pack\" with this pack's id (its folder's name in the library) in a terminal." : " Run this in a terminal:";

    public static Failed NotInstalled(Item item) => new(
        "Find similar needs the shelf-meaning add-on, which is its own download on Asset Shelf's release page (shelf-meaning-<version>-<platform>). "
        + "Put shelf-meaning beside Asset Shelf or on the PATH. It then has to read a pack's pictures once before that pack's assets can be compared (the first run downloads its model, about 1.5 GB)."
        + Embed(item), setup: true, EmbedCommand(item.Pack));

    /// <summary>What the add-on said when it stopped without an answer, as something the user can act on.</summary>
    public static Failed Explain(int exitCode, string stderr, Item item)
    {
        string said = Untrusted.Text(stderr, 4000).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        if (said.StartsWith("shelf-meaning: ", StringComparison.Ordinal))
        {
            said = said["shelf-meaning: ".Length..];
        }

        if (said.Contains("no vector yet", StringComparison.Ordinal) || said.Contains("No pack has meaning vectors", StringComparison.Ordinal))
        {
            return new Failed($"shelf-meaning has not read the pictures of {item.Name}'s pack yet, so it has nothing to compare (the first run downloads its model, about 1.5 GB)."
                + Embed(item), setup: true, EmbedCommand(item.Pack));
        }

        return new Failed(said.Length > 0 ? $"shelf-meaning said: {said[..Math.Min(said.Length, 300)]}"
            : $"shelf-meaning stopped without an answer (exit code {exitCode}); it runs under a {Memory} memory cap and may have run out");
    }

    /// <summary>Asks the add-on for the assets nearest to <paramref name="item"/> and returns those of
    /// <paramref name="items"/> it names, nearest first. Throws <see cref="Failed"/> with what to do otherwise.</summary>
    public static async Task<List<Item>> LikeAsync(string addOn, Item item, IEnumerable<Item> items, int limit)
    {
        ProcessStartInfo psi = Run.Capped(Memory, false, addOn, "like", Id(item), "--limit", limit.ToString(CultureInfo.InvariantCulture));
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        Process p;
        try
        {
            p = Process.Start(psi)!;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new Failed($"shelf-meaning could not be started: {e.Message}");
        }

        using (p)
        {
            Task<string> err = p.StandardError.ReadToEndAsync();
            Task<string> answer = p.StandardOutput.ReadToEndAsync();
            using var patience = new CancellationTokenSource(Patience);
            try
            {
                await p.WaitForExitAsync(patience.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                p.Kill(entireProcessTree: true);
                throw new Failed($"shelf-meaning gave no answer in {Patience.TotalMinutes:0} minutes and was stopped");
            }

            string json = await answer.ConfigureAwait(false), said = await err.ConfigureAwait(false);
            return p.ExitCode == 0 ? Parse(json, items, limit) : throw Explain(p.ExitCode, said, item);
        }
    }

    /// <summary>The add-on's answer, a JSON list of {"id", "score"} with the nearest first, as the library's own
    /// assets in that order. Ids the library does not have (it changed since) are left out.</summary>
    public static List<Item> Parse(string json, IEnumerable<Item> items, int limit)
    {
        var rank = new Dictionary<(string Pack, string Path), int>();
        try
        {
            using JsonDocument d = JsonDocument.Parse(json);
            foreach (JsonElement e in d.RootElement.EnumerateArray())
            {
                if (rank.Count >= limit)
                {
                    break;
                }

                // <pack id>/<asset path>: pack ids hold no slash, paths may
                if (e.TryGetProperty("id", out JsonElement v) && v.GetString() is { } id && id.IndexOf('/') is > 0 and var slash)
                {
                    rank.TryAdd((id[..slash], id[(slash + 1)..]), rank.Count);
                }
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new Failed("shelf-meaning's answer could not be read (is it an older or newer version than Asset Shelf?)");
        }

        var found = new Item?[rank.Count];
        foreach (Item i in items)
        {
            if (i.Published is null && rank.TryGetValue((i.Pack.Id, i.Path), out int n))
            {
                found[n] ??= i;
            }
        }

        return [.. found.OfType<Item>()];
    }
}
