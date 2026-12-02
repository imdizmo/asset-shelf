using System.Text.Json;

namespace AssetShelf;

/// <summary>What one project wants from the library: the styles and themes that suit it, words that hide assets, and the
/// user's own verdict on single packs. A pack's fit ("Good", "Maybe", "Unlikely", "Unknown") is worked out per project.</summary>
public sealed class Project
{
    public string Name { get; set; } = "My project";
    public List<string> Styles { get; set; } = [];
    public List<string> Themes { get; set; } = [];

    /// <summary>Words that hide an asset: in its name, its pack's title, tags, style or theme (spaces and dashes ignored).</summary>
    public List<string> Hide { get; set; } = [];

    /// <summary>The user's own verdict by pack id; wins over the guess.</summary>
    public Dictionary<string, string> Fit { get; set; } = [];

    /// <summary>The project's own content folders (an Unreal project's Content, a Unity Assets folder): `shelf find`
    /// lists what is already there before the library.</summary>
    public List<string> Folders { get; set; } = [];

    public static readonly string[] Fits = ["Good", "Maybe", "Unknown", "Unlikely"];

    /// <summary>Added to a search score so the packs that suit the project come first.</summary>
    public int Bonus(Pack p) => FitOf(p) switch { "Good" => 3, "Maybe" => 1, "Unlikely" => -3, _ => 0 };

    /// <summary>The fit a pack's style and theme give, without the user's verdict.</summary>
    public string Guess(Pack p)
    {
        if (Styles.Count == 0 && Themes.Count == 0)
        {
            return "Unknown";
        }

        bool? style = p.Style.Length == 0 ? null : Styles.Contains(p.Style), theme = p.Theme.Length == 0 ? null : Themes.Contains(p.Theme);
        bool neutral = Sorting.NeutralTypes.Contains(p.Type);
        if ((style == false && Styles.Count > 0) || (theme == false && Themes.Count > 0))
        {
            return neutral && style != false ? "Maybe" : "Unlikely";
        }

        if ((style == true && (theme == true || Themes.Count == 0)) || (theme == true && Styles.Count == 0))
        {
            return "Good";
        }

        return style == true || theme == true || neutral ? "Maybe" : "Unknown";
    }

    public string FitOf(Pack p) => Fit.GetValueOrDefault(p.Id) ?? Guess(p);

    private static string Flat(string s) => s.ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");

    private readonly Dictionary<string, string> _packWords = [];

    public bool Hides(Item i)
    {
        if (Hide.Count == 0)
        {
            return false;
        }

        if (!_packWords.TryGetValue(i.Pack.Id, out string? pack))
        {
            _packWords[i.Pack.Id] = pack = Flat($"{i.Pack.Title},{string.Join(',', i.Pack.Tags)},{i.Pack.Style},{i.Pack.Theme}");
        }

        string name = Flat(i.Name);
        return Hide.Any(w => Flat(w) is { Length: > 0 } f && (pack.Contains(f, StringComparison.Ordinal) || name.Contains(f, StringComparison.Ordinal)));
    }

    public bool Hides(Pack p) => Hide.Any(w => Flat(w) is { Length: > 0 } f && Flat($"{p.Title},{string.Join(',', p.Tags)},{p.Style},{p.Theme}").Contains(f, StringComparison.Ordinal));

    /// <summary>Call after changing <see cref="Hide"/>.</summary>
    public void Changed() => _packWords.Clear();
}

/// <summary>The user's projects, in projects.json beside settings.json, written whole after each change.</summary>
public sealed class Projects
{
    public int Current { get; set; }
    public List<Project> List { get; set; } = [new()];

    public static string FilePath => Path.Combine(Path.GetDirectoryName(Settings.FilePath)!, "projects.json");

    public Project Now => List[Math.Clamp(Current, 0, List.Count - 1)];

    public static Projects Load()
    {
        try
        {
            Projects p = File.Exists(FilePath) ? JsonSerializer.Deserialize<Projects>(File.ReadAllBytes(FilePath)) ?? new() : new();
            if (p.List.Count == 0)
            {
                p.List.Add(new());
            }

            return p;
        }
        catch (JsonException)
        {
            File.Copy(FilePath, FilePath + ".bad", overwrite: true);
            return new();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllBytes(FilePath + ".part", JsonSerializer.SerializeToUtf8Bytes(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(FilePath + ".part", FilePath, overwrite: true);
    }
}
