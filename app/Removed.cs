using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AssetShelf.Look;

namespace AssetShelf;

/// <summary>Packs taken out of the library on purpose: &lt;packs&gt;/removed.json, one entry per pack folder (title, Fab
/// listing, date). The sync tools read it (tools/removed.py) and leave those packs alone although the source still has
/// them. It lives in the library, so every computer and the nightly check follow the same list.</summary>
public static class Removed
{
    private static string FileOf(string packs) => Path.Combine(packs, "removed.json");

    /// <summary>The list, empty when there is none. A list that cannot be read throws (JsonException): it is never
    /// written over.</summary>
    public static JsonObject Load(string packs) =>
        File.Exists(FileOf(packs)) ? JsonNode.Parse(File.ReadAllBytes(FileOf(packs)))?.AsObject() ?? [] : [];

    private static void Save(string packs, JsonObject list)
    {
        string f = FileOf(packs);
        File.WriteAllText(f + ".part", list.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(f + ".part", f, overwrite: true);
    }

    /// <summary>Notes the pack as removed, then deletes its index folder and its files. The note is written first, so
    /// a sync that runs meanwhile does not fetch the pack again; whatever a failed delete leaves can be deleted by hand.</summary>
    public static void Take(Settings s, string folder, string title, string url)
    {
        if (folder.Length == 0 || folder is "." or ".." || folder != Path.GetFileName(folder))
        {
            throw new IOException($"Not a pack folder: {folder}");
        }

        JsonObject list = Load(s.Packs);
        list[folder] = new JsonObject { ["title"] = title, ["listing"] = Listing(Path.Combine(s.Packs, folder), url), ["removed"] = DateTime.Now.ToString("yyyy-MM-dd") };
        Save(s.Packs, list);
        foreach (string root in new[] { s.Index, s.Packs })
        {
            string dir = Path.Combine(root, folder);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);  // a link inside is deleted, not followed
            }
        }
    }

    /// <summary>Takes a pack off the list: the next sync offers it as new again.</summary>
    public static void Allow(string packs, string folder)
    {
        JsonObject list = Load(packs);
        list.Remove(folder);
        Save(packs, list);
    }

    /// <summary>The pack's Fab listing id (the sync wrote it into the pack's pack.json; else from its store address), or
    /// null. A new build of a listing gets a new folder name, so the listing is what keeps it out.</summary>
    private static string? Listing(string packDir, string url)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllBytes(Path.Combine(packDir, "pack.json")))?["listing"]?.GetValue<string>() is { Length: > 0 } l)
            {
                return l;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
        }

        Match m = Regex.Match(url, "listings/([0-9a-f-]{36})");
        return m.Success ? m.Groups[1].Value : null;
    }
}

/// <summary>File &gt; Removed packs…: the list, each pack with "Allow again".</summary>
public sealed class RemovedDialog : Window
{
    public RemovedDialog(string packs)
    {
        Title = "Removed packs";
        Width = 560;
        Height = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Look.Theme.SurfacePage;
        var rows = new StackPanel { Spacing = 6, Margin = new Thickness(14) };
        TextBlock Line(string text) => new() { Text = text, FontSize = Look.Theme.Label, Foreground = Look.Theme.TextSecondary, TextWrapping = TextWrapping.Wrap, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        void Fill(string? note = null)
        {
            rows.Children.Clear();
            JsonObject list = Removed.Load(packs);
            rows.Children.Add(Line(note ?? (list.Count == 0 ? "No pack has been removed. A pack's page in the Packs view has \"Remove from the library…\"."
                : "A sync leaves these packs alone although the source still has them. \"Allow again\" takes a pack off the list: the next sync offers it as new.")));
            foreach (var (folder, row) in list.OrderBy(r => r.Value?["title"]?.ToString() ?? r.Key, StringComparer.OrdinalIgnoreCase).ToList())
            {
                Button allow = Chrome.TextButton("Allow again", "Take it off this list: the next sync offers it as new.");
                allow.Click += (_, _) =>
                {
                    try
                    {
                        Removed.Allow(packs, folder);
                        Fill();
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Fill($"The list could not be saved: {e.Message}");
                    }
                };
                var line = new DockPanel();
                DockPanel.SetDock(allow, Dock.Right);
                line.Children.Add(allow);
                line.Children.Add(Line($"{row?["title"] ?? folder}  ·  removed {row?["removed"]}"));
                rows.Children.Add(line);
            }
        }

        Fill();
        Content = new ScrollViewer { Content = rows };
    }
}
