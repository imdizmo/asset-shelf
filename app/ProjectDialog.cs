using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AssetShelf.Look;

namespace AssetShelf;

/// <summary>A project's name and what suits it: the styles and themes it wants. Changes are made on the project as they
/// are ticked; the caller saves when the window closes. True when the project was deleted.</summary>
public sealed class ProjectDialog : Window
{
    public ProjectDialog(Projects all)
    {
        Project p = all.Now;
        Title = "Project";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Look.Theme.SurfacePage;
        var name = new TextBox { Text = p.Name, FontSize = Look.Theme.Body };
        name.TextChanged += (_, _) => p.Name = (name.Text ?? "").Trim() is { Length: > 0 } t ? t : "Project";
        TextBlock Label(string s) => new() { Text = s, FontSize = Look.Theme.Label, Foreground = Look.Theme.TextSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        var body = new StackPanel { Margin = new Thickness(16), Spacing = 4, Children = { Label("Name"), name, Label("Styles this project wants") } };
        foreach (string s in Sorting.Styles)
        {
            body.Children.Add(new CheckRow(s, "", p.Styles.Contains(s), $"Packs in the {s.ToLowerInvariant()} style suit this project.", on => Set(p.Styles, s, on)));
        }

        body.Children.Add(Label("Themes this project wants"));
        foreach (string s in Sorting.Themes)
        {
            body.Children.Add(new CheckRow(s, "", p.Themes.Contains(s), $"Packs with a {s.ToLowerInvariant()} theme suit this project.", on => Set(p.Themes, s, on)));
        }

        body.Children.Add(Label("A pack in a wanted style and theme is Good, one in another style or theme is Unlikely. Systems, animations, effects, sounds and materials are Maybe unless their style is wrong. Packs that say nothing about their look stay Unknown. Your own verdict on a pack, set where the pack is shown, wins over this."));
        Button delete = Chrome.TextButton("Delete this project", "Remove the project with its hidden words and verdicts.");
        delete.IsVisible = all.List.Count > 1;
        delete.Click += (_, _) =>
        {
            all.List.Remove(p);
            all.Current = 0;
            Close(true);
        };
        Button done = Chrome.PrimaryButton("check", "Done", "Close.");
        done.Click += (_, _) => Close(false);
        var buttons = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(done, Dock.Right);
        buttons.Children.Add(done);
        buttons.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { delete } });
        body.Children.Add(buttons);
        Content = body;
        Opened += (_, _) => name.Focus();
    }

    private static void Set(List<string> list, string value, bool on)
    {
        list.Remove(value);
        if (on)
        {
            list.Add(value);
        }
    }
}
