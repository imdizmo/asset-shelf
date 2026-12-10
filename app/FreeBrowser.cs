using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AssetShelf.Look;

namespace AssetShelf;

/// <summary>Browse free assets…: the catalog tools/free_catalog.py builds (publishers and packs from the Free Game Dev
/// Assets catalog, Poly Haven, ambientCG) as tiles with pictures, and what the source says of the picked one: its
/// description, licence, tags, formats and page. Nothing is downloaded but the pictures, and those only from the hosts
/// in <see cref="Hosts"/>; entries of a source with a downloader can be added to the library.</summary>
public sealed class FreeBrowser : Window
{
    public sealed record Row(string Id, string Source, string Title, string Publisher, string Category, string Licence, bool Credit, string Summary,
        string Tags, string Formats, string Thumb, string Url, string LicenceUrl, string Verified, string Get, string GetId, bool Have, string Search);

    /// <summary>The only hosts a picture is fetched from (the same list as in free_catalog.py).</summary>
    private static readonly string[] Hosts = ["tmhsdigital.github.io", "cdn.polyhaven.com", "acg-media.struffelproductions.com", "quaternius.com", "media.sketchfab.com"];

    /// <summary>Sketchfab is too large to keep as a list: picking it as the source searches it live (its public search,
    /// models that may be downloaded, CC0 and CC Attribution only). Results are shown, never added from here.</summary>
    private const string Sketchfab = "Sketchfab (live search)";
    private static readonly HttpClient Api = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 2 << 20 };
    private int _searchNo;

    public static string Folder => Path.Combine(Path.GetDirectoryName(Sender.Outbox())!, "free");

    public static string CatalogFile => Path.Combine(Folder, "catalog.json");

    private const long DiskBudget = 300L << 20;  // pictures kept on disk; the oldest go first
    private const int MaxPicture = 4 << 20;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = MaxPicture };
    private static readonly SemaphoreSlim Net = new(6);

    private const double CardMin = 190, CoverH = 124;
    private readonly ListBox _grid = new();
    private readonly StackPanel _details = new() { Spacing = 8, Margin = new Thickness(16) };
    private readonly TextBlock _count = new() { FontSize = Look.Theme.Label, Foreground = Look.Theme.TextSecondary, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _search = new() { PlaceholderText = "Search names, publishers, tags…", FontSize = Look.Theme.Body };
    private readonly ComboBox _source = new(), _category = new(), _licence = new() { ItemsSource = new[] { "Any licence", "No credit needed", "Credit needed" }, SelectedIndex = 0 };
    private readonly Func<Row, string, Task<string>>? _add;
    private List<Row> _all = [], _shown = [];
    private string _built = "";
    private Row? _picked;
    private int _perRow = 4;
    private double _cardW = CardMin;
    private bool _filling;

    /// <param name="add">Adds an entry to the library at a texture resolution and says how it went; null where the
    /// library is not this user's to fill.</param>
    /// <param name="rebuild">Builds the catalog again from the sources; false when that failed.</param>
    public FreeBrowser(Func<Row, string, Task<string>>? add, Func<Task<bool>> rebuild)
    {
        _add = add;
        Title = "Browse free assets";
        Width = 1280;
        Height = 820;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Look.Theme.SurfacePage;

        _grid.ItemTemplate = new FuncDataTemplate<Row[]?>((row, _) => MakeRow(row), supportsRecycling: false);
        _grid.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        _grid.Background = Brushes.Transparent;
        _grid.Padding = new Thickness(8, 6, 8, 8);
        _grid.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(TemplatedControl.PaddingProperty, new Thickness(0)), new Setter(Layoutable.MinHeightProperty, 0.0) },
        });
        foreach (string state in new[] { ":pointerover", ":selected", ":selected:pointerover", ":pressed" })
        {
            _grid.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Class(state).Template().OfType<ContentPresenter>())
            {
                Setters = { new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent) },
            });
        }

        _grid.SizeChanged += (_, e) =>
        {
            double room = e.NewSize.Width - 30;
            int n = Math.Max(1, (int)(room / (CardMin + 4)));
            double w = Math.Floor(room / n) - 4;
            if (n != _perRow || Math.Abs(w - _cardW) > 0.5)
            {
                (_perRow, _cardW) = (n, w);
                FillGrid();
            }
        };

        Button refresh = Chrome.TextButton("Refresh", "Read the sources again (the nightly check also does).");
        refresh.Click += async (_, _) =>
        {
            refresh.IsEnabled = false;
            _count.Text = "Reading the sources…";
            bool ok = await rebuild();
            refresh.IsEnabled = true;
            Load();
            if (!ok)
            {
                _count.Text = "The sources could not be read (see the debug log) · " + _count.Text;
            }
        };
        _search.TextChanged += (_, _) => Filter();
        foreach (ComboBox c in new[] { _source, _category, _licence })
        {
            c.SelectionChanged += (_, _) => Filter();
        }

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto,8,Auto,8,Auto,8,Auto"), Margin = new Thickness(16, 12, 16, 4), Children = { _search, Col(_source, 2), Col(_category, 4), Col(_licence, 6), Col(refresh, 8) } };
        _count.Margin = new Thickness(18, 0, 16, 2);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(_count, Dock.Top);
        var side = new Border { Width = 380, Background = Look.Theme.SurfacePanel, BorderBrush = Look.Theme.BorderSubtle, BorderThickness = new Thickness(1, 0, 0, 0), Child = new ScrollViewer { Content = _details } };
        DockPanel.SetDock(side, Dock.Right);
        Content = new DockPanel { Children = { side, top, _count, _grid } };

        Load();
        _ = Task.Run(Prune);
    }

    private static Control Col(Control c, int col)
    {
        Grid.SetColumn(c, col);
        return c;
    }

    // ---- the catalog ----

    private void Load()
    {
        var rows = new List<Row>();
        try
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllBytes(CatalogFile));
            _built = d.RootElement.TryGetProperty("built", out JsonElement b) ? Untrusted.Text(b.ToString(), 20) : "";
            // everything in the file is other people's text: cut, cleaned, shown as text only
            static string S(JsonElement e, string k, int max = 200) => e.TryGetProperty(k, out JsonElement v) && v.ValueKind == JsonValueKind.String ? Untrusted.Text(v.GetString() ?? "", max) : "";
            static string L(JsonElement e, string k) => e.TryGetProperty(k, out JsonElement v) && v.ValueKind == JsonValueKind.Array
                ? Untrusted.Text(string.Join(", ", v.EnumerateArray().Select(x => x.ToString())), 300) : "";
            static bool B(JsonElement e, string k) => e.TryGetProperty(k, out JsonElement v) && v.ValueKind == JsonValueKind.True;
            foreach (JsonElement e in d.RootElement.GetProperty("rows").EnumerateArray().Take(20000))
            {
                rows.Add(new Row(S(e, "id"), S(e, "source"), S(e, "title"), S(e, "publisher"), S(e, "category"), S(e, "licence"), B(e, "credit"), S(e, "summary", 900),
                    L(e, "tags"), L(e, "formats"), S(e, "thumb", 400), S(e, "url", 400), S(e, "licence_url", 400), S(e, "verified"), S(e, "get"), S(e, "get_id"), B(e, "have"),
                    $"{S(e, "title")} {S(e, "publisher")} {S(e, "source")} {S(e, "category")} {L(e, "tags")} {S(e, "summary", 900)}".ToLowerInvariant()));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Write("free", $"the catalog could not be read: {e.Message}");
        }

        _all = rows;
        _filling = true;
        (object? src, object? cat) = (_source.SelectedItem, _category.SelectedItem);
        _source.ItemsSource = new[] { "Every source" }.Concat(rows.Select(r => r.Source).Distinct().Order()).Append(Sketchfab).ToArray();
        _category.ItemsSource = new[] { "Every kind" }.Concat(rows.Select(r => r.Category).Where(c => c.Length > 0).Distinct().Order()).ToArray();
        _source.SelectedIndex = Math.Max(0, Array.IndexOf((string[])_source.ItemsSource, src));
        _category.SelectedIndex = Math.Max(0, Array.IndexOf((string[])_category.ItemsSource, cat));
        _filling = false;
        Filter();
    }

    private void Filter()
    {
        if (_filling)
        {
            return;
        }

        _searchNo++;  // a live search still on its way is no longer wanted
        _category.IsEnabled = (string?)_source.SelectedItem != Sketchfab;
        if (!_category.IsEnabled)
        {
            _ = SketchfabAsync(_searchNo);
            return;
        }

        string[] words = (_search.Text ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? src = _source.SelectedIndex > 0 ? (string?)_source.SelectedItem : null, cat = _category.SelectedIndex > 0 ? (string?)_category.SelectedItem : null;
        _shown = [.. _all.Where(r => (src is null || r.Source == src) && (cat is null || r.Category == cat)
            && _licence.SelectedIndex switch { 1 => !r.Credit, 2 => r.Credit, _ => true } && words.All(w => r.Search.Contains(w, StringComparison.Ordinal)))];
        _count.Text = _all.Count == 0 ? "No catalog yet: press Refresh." : $"{_shown.Count:N0} of {_all.Count:N0} · sources read {_built}";
        FillGrid();
        if (_picked is null || !_shown.Contains(_picked))
        {
            Pick(null);
        }
    }

    private async Task SketchfabAsync(int mine)
    {
        await Task.Delay(600);  // while typing, only the last search is sent
        if (mine != _searchNo)
        {
            return;
        }

        string q = Uri.EscapeDataString((_search.Text ?? "").Trim());
        _count.Text = "Searching Sketchfab…";
        var rows = new List<Row>();
        try
        {
            foreach (string licence in _licence.SelectedIndex switch { 1 => new[] { "cc0" }, 2 => ["by"], _ => ["cc0", "by"] })
            {
                string json = await Api.GetStringAsync($"https://api.sketchfab.com/v3/search?type=models&downloadable=true&license={licence}&count=24&q={q}{(q.Length == 0 ? "&sort_by=-likeCount" : "")}");
                if (mine != _searchNo)
                {
                    return;
                }

                using JsonDocument d = JsonDocument.Parse(json);
                static string S(JsonElement e, string k, int max = 200) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out JsonElement v) && v.ValueKind == JsonValueKind.String ? Untrusted.Text(v.GetString() ?? "", max) : "";
                static JsonElement O(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out JsonElement v) ? v : default;
                foreach (JsonElement e in d.RootElement.GetProperty("results").EnumerateArray())
                {
                    if (O(e, "isAgeRestricted").ValueKind == JsonValueKind.True)
                    {
                        continue;
                    }

                    JsonElement images = O(O(e, "thumbnails"), "images");
                    string thumb = images.ValueKind == JsonValueKind.Array
                        ? S(images.EnumerateArray().OrderBy(i => Math.Abs((O(i, "width").ValueKind == JsonValueKind.Number ? O(i, "width").GetInt32() : 0) - 720)).FirstOrDefault(), "url", 400) : "";
                    string tags = O(e, "tags").ValueKind == JsonValueKind.Array ? Untrusted.Text(string.Join(", ", O(e, "tags").EnumerateArray().Select(t => S(t, "name", 40)).Take(12)), 300) : "";
                    string faces = O(e, "faceCount").ValueKind == JsonValueKind.Number ? $"{O(e, "faceCount").GetInt64():N0} faces. " : "";
                    rows.Add(new Row("sketchfab:" + S(e, "uid"), "Sketchfab", S(e, "name"), S(O(e, "user"), "displayName"), "3d", licence == "cc0" ? "CC0" : "CC-BY-4.0", licence != "cc0",
                        faces + S(e, "description", 900), tags, "", thumb, S(e, "viewerUrl", 400), "", "", "", "", false, ""));
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Write("free", $"Sketchfab search: {e.Message}");
            _count.Text = "Sketchfab did not answer.";
            return;
        }

        _shown = rows;
        _count.Text = $"{rows.Count} from Sketchfab (the first results only: narrow the search for others) · models that may be downloaded, CC0 and CC Attribution";
        FillGrid();
        Pick(null);
    }

    private void FillGrid()
    {
        var rows = new List<Row[]>();
        for (int i = 0; i < _shown.Count; i += _perRow)
        {
            rows.Add(_shown.Skip(i).Take(_perRow).ToArray());
        }

        _grid.ItemsSource = rows;
    }

    // ---- tiles ----

    private Control MakeRow(Row[]? row)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Height = CoverH + 68 };
        foreach (Row r in row ?? [])
        {
            panel.Children.Add(MakeCard(r));
        }

        return panel;
    }

    private Border MakeCard(Row r)
    {
        var card = new Border
        {
            Width = _cardW,
            Height = CoverH + 64,
            Margin = new Thickness(2),
            Padding = new Thickness(6),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(2),
            BorderBrush = r == _picked ? Look.Theme.Selection : Brushes.Transparent,
            Background = Look.Theme.SurfacePanel,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel
            {
                Children =
                {
                    Picture(r, CoverH, 400),
                    new TextBlock { Text = r.Title, FontSize = Look.Theme.Label, FontWeight = FontWeight.SemiBold, Foreground = Look.Theme.TextPrimary, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 6, 2, 0) },
                    new TextBlock { Text = $"{r.Licence} · {(r.Publisher.Length > 0 && r.Publisher != r.Source ? r.Publisher : r.Source)}{(r.Have ? " · in the library" : "")}", FontSize = Look.Theme.Caption, Foreground = Look.Theme.TextTertiary, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 2, 2, 0) },
                },
            },
        };
        card.PointerEntered += (_, _) => card.Background = Look.Theme.SurfaceRaised;
        card.PointerExited += (_, _) => card.Background = Look.Theme.SurfacePanel;
        card.PointerPressed += (_, _) =>
        {
            Pick(r);
            foreach (Border b in _grid.GetVisualDescendants().OfType<Border>().Where(b => b.Tag is Row))
            {
                b.BorderBrush = b.Tag == (object)r ? Look.Theme.Selection : Brushes.Transparent;
            }
        };
        card.Tag = r;
        return card;
    }

    private static Border Picture(Row r, double height, int width)
    {
        var img = new Image { Stretch = Stretch.Uniform };  // a source's square picture is shown whole, not cropped
        if (r.Thumb.Length > 0)
        {
            img.AttachedToVisualTree += async (_, _) =>
            {
                if (await PictureAsync(r.Thumb, img.IsAttachedToVisualTree) is { } file && img.IsAttachedToVisualTree())
                {
                    Thumbs.Get(file, b =>
                    {
                        if (img.IsAttachedToVisualTree())
                        {
                            img.Source = b;
                        }
                    }, width);
                }
            };
            img.DetachedFromVisualTree += (_, _) => img.Source = null;
        }

        return new Border
        {
            Height = height,
            CornerRadius = new CornerRadius(Look.Theme.Radius2),
            ClipToBounds = true,
            Background = Look.Theme.SurfaceSunken,
            Child = r.Thumb.Length > 0 ? img : new Look.Icon("box", 28) { Foreground = Look.Theme.TextTertiary, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
    }

    // ---- what the source says of the picked one ----

    private void Pick(Row? r)
    {
        _picked = r;
        _details.Children.Clear();
        if (r is null)
        {
            _details.Children.Add(new TextBlock
            {
                Text = "Pick an entry to see what its source says of it. Publishers and packs come from the Free Game Dev Assets catalog (its data is CC0, each licence read at its source and dated); single assets from Poly Haven and ambientCG (CC0; powered by Poly Haven); packs from Quaternius (CC0); Sketchfab is searched live when picked as the source. Check a source's own terms before you ship.",
                FontSize = Look.Theme.Label,
                Foreground = Look.Theme.TextSecondary,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        TextBlock Line(string text, IBrush? colour = null) => new() { Text = text, FontSize = Look.Theme.Label, Foreground = colour ?? Look.Theme.TextSecondary, TextWrapping = TextWrapping.Wrap };
        _details.Children.Add(Picture(r, 210, 800));
        _details.Children.Add(new TextBlock { Text = r.Title, FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = Look.Theme.TextPrimary, TextWrapping = TextWrapping.Wrap });
        _details.Children.Add(Line(r.Publisher.Length > 0 && r.Publisher != r.Source ? $"{r.Publisher} · listed by {r.Source}" : r.Source));
        _details.Children.Add(Line($"{r.Licence} · {(r.Credit ? "credit needed" : "no credit needed")}{(r.Verified.Length > 0 ? $" · licence read at its source on {r.Verified}" : "")}", r.Credit ? Look.Theme.Warning : Look.Theme.Success));
        if (r.Summary.Length > 0)
        {
            _details.Children.Add(Line(r.Summary, Look.Theme.TextPrimary));
        }

        foreach ((string label, string text) in new[] { ("Kind", r.Category), ("Formats", r.Formats), ("Tags", r.Tags) })
        {
            if (text.Length > 0)
            {
                _details.Children.Add(Line($"{label}: {text}"));
            }
        }

        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        void Link(string text, string url, string tip)
        {
            // only an https page is ever opened, and the button says where it leads
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttps)
            {
                Button b = Chrome.TextButton($"{text} ({u.Host})", tip);
                b.Click += async (_, _) => await Launcher.LaunchUriAsync(u);
                buttons.Children.Add(b);
            }
        }

        Link("Open its page", r.Url, "Open the source's own page in the browser.");
        Link("Licence page", r.LicenceUrl, "Open the page the licence was read from.");
        _details.Children.Add(buttons);

        if (r.Get.Length > 0 && r.Have)
        {
            _details.Children.Add(Line("Already in the library."));
        }
        else if (r.Get.Length > 0 && _add is not null)
        {
            bool itch = r.Get == "itch";  // a pack's own files: no resolution to choose
            var res = new ComboBox { ItemsSource = new[] { "1k", "2k", "4k" }, SelectedIndex = 1, IsVisible = !itch };
            ToolTip.SetTip(res, "Texture resolution to download (2k: a good start; 4k files are four times larger).");
            Button add = Chrome.PrimaryButton("download", "Add to library", itch ? "Download this free pack from itch.io into the library (needs File > Sign in to itch.io… once), then index it."
                : "Download it into the library with its CC0 record, then index it.");
            TextBlock said = Line("");
            add.Click += async (_, _) =>
            {
                add.IsEnabled = false;
                said.Text = "Downloading and indexing…";
                said.Text = await _add(r, (string)res.SelectedItem!);
                add.IsEnabled = true;
            };
            _details.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, res } });
            _details.Children.Add(said);
        }
        else if (r.Source == "Sketchfab")
        {
            _details.Children.Add(Line("Anyone can upload to Sketchfab: check that the uploader made the model before you use it. Download it from its page (a Sketchfab account is needed); it can then be added to the library as a loose pack.", Look.Theme.Warning));
        }
        else if (r.Get.Length == 0)
        {
            _details.Children.Add(Line("Asset Shelf has no downloader for this source: get it from its page, and it can be added to the library as a loose pack.", Look.Theme.TextTertiary));
        }
    }

    // ---- pictures: fetched on first sight, kept on disk ----

    /// <summary>The picture's file in the disk cache; null when the link is not https on one of <see cref="Hosts"/>, the
    /// picture is over <see cref="MaxPicture"/>, the host does not answer, or nobody wants it any more.</summary>
    private static async Task<string?> PictureAsync(string url, Func<bool> wanted)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u) || u.Scheme != Uri.UriSchemeHttps || !Hosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        string dir = Path.Combine(Folder, "thumbs"), file = Path.Combine(dir, Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant());
        if (File.Exists(file))
        {
            return file;
        }

        await Net.WaitAsync().ConfigureAwait(true);
        try
        {
            if (!wanted())
            {
                return null;  // scrolled past while it waited
            }

            byte[] b = await Http.GetByteArrayAsync(u).ConfigureAwait(true);
            Directory.CreateDirectory(dir);
            string part = $"{file}.{Guid.NewGuid():N}.part";
            await File.WriteAllBytesAsync(part, b).ConfigureAwait(true);
            File.Move(part, file, true);
            return file;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            return null;  // ponytail: a picture that cannot be fetched shows as empty, and is tried again next time
        }
        finally
        {
            Net.Release();
        }
    }

    /// <summary>Keeps the pictures on disk under <see cref="DiskBudget"/>: the oldest are deleted.</summary>
    private static void Prune()
    {
        try
        {
            var files = new DirectoryInfo(Path.Combine(Folder, "thumbs")).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            long kept = 0;
            foreach (FileInfo f in files)
            {
                kept += f.Length;
                if (kept > DiskBudget || f.Name.EndsWith(".part", StringComparison.Ordinal))
                {
                    f.Delete();
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // nothing cached yet, or a file in use: the next opening tries again
        }
    }
}
