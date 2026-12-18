using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AssetShelf;

/// <summary>Puts meshes into a Godot project: each becomes one self-contained .glb (blender/to_glb.py, the conversion
/// Groundwork's send uses) at &lt;project&gt;/assets/asset_shelf/&lt;pack&gt;/&lt;asset&gt;.glb, where Godot imports it by itself the
/// next time its editor gets the focus. Built in a hidden folder beside the destination and moved in when complete; a
/// file that is already there is never replaced.</summary>
public static partial class GodotSender
{
    /// <summary>Where sent assets go, inside the project.</summary>
    public const string Folder = "assets/asset_shelf";

    /// <summary>A Godot project is a folder holding project.godot.</summary>
    public static bool IsProject(string dir) => dir.Length > 0 && File.Exists(Path.Combine(dir, "project.godot"));

    /// <summary>A pack's or an asset's name as a file name: letters, digits, '_', '-' and '.' only (names come from
    /// third-party files), nothing in front that hides the file from Godot (a dot) or reads as an option (a dash), not
    /// one of Windows' device names (a project is often shared between systems), 80 characters at most.</summary>
    public static string Safe(string name)
    {
        string t = UnsafeRx().Replace(name, "_").Trim('.', '_', '-');
        if (t.Length > 80)
        {
            t = t[..80].TrimEnd('.', '_', '-');
        }

        return t.Length == 0 ? "asset" : DeviceRx().IsMatch(t) ? "_" + t : t;
    }

    [GeneratedRegex(@"[^A-Za-z0-9_.-]+")]
    private static partial Regex UnsafeRx();

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceRx();

    /// <summary>What the send takes: Unreal meshes and a raw pack's models. A raw pack's pictures, sounds and map sets
    /// hold no mesh, and one of them must not answer "already in the project" for the model of the same name.</summary>
    public static bool Takes(Item i) => (i.Raw || i.Kind == "Mesh") && i.Kind is not ("Texture" or "Sound" or "Material");

    /// <summary>The file names (without .glb) the picked assets go by. A name depends on the asset alone, never on what
    /// else was picked, so a second send finds the first one's file and "already in the project" is true of this very
    /// asset: the asset's plain name, and when other models of its pack reduce to the same file name (a model.fbx in
    /// every folder, names that differ only in letters a file name here cannot hold, or only in upper and lower case)
    /// each of them gets a short hash of its path in the pack added. <paramref name="library"/>: every asset, read once.</summary>
    public static Dictionary<Item, string> Names(IReadOnlyCollection<Item> picked, IEnumerable<Item> library)
    {
        HashSet<Pack> packs = [.. picked.Select(i => i.Pack)];
        var sharedBy = new Dictionary<(Pack, string), int>();
        foreach (Item i in library)
        {
            if (packs.Contains(i.Pack) && Takes(i))
            {
                (Pack, string) key = (i.Pack, Plain(i).ToUpperInvariant());
                sharedBy[key] = sharedBy.GetValueOrDefault(key) + 1;
            }
        }

        var names = new Dictionary<Item, string>();
        foreach (Item i in picked)
        {
            string plain = Plain(i);
            names[i] = sharedBy.GetValueOrDefault((i.Pack, plain.ToUpperInvariant())) > 1
                ? Safe($"{plain[..Math.Min(plain.Length, 71)]}_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(i.Path)))[..8]}") : plain;
        }

        return names;
    }

    // A file name is cut at 80 characters. What tells two assets apart sits at the end (a hash-named asset is called by
    // its pack's title plus the hash's start): keep the end.
    private static string Plain(Item i)
    {
        string model = GroundworkSender.Model(i);
        return Safe(model.Length > 80 ? model[..72] + model[^8..] : model);
    }

    /// <summary>The file an asset goes to: &lt;project&gt;/assets/asset_shelf/&lt;pack&gt;/&lt;asset&gt;.glb. Refuses a folder that is
    /// not a Godot project, and a path that would leave it: by its name, or through a link on the way (a linked assets/
    /// folder would put the file somewhere else on the disk).</summary>
    public static string Destination(string project, string pack, string asset)
    {
        if (!IsProject(project))
        {
            throw new InvalidOperationException($"{project} has no project.godot: not a Godot project");
        }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
        string dir = root;
        foreach (string part in Folder.Split('/').Append(Safe(pack)))
        {
            dir = Path.Combine(dir, part);
            if (new DirectoryInfo(dir).LinkTarget is not null)
            {
                throw new InvalidOperationException($"{Path.GetRelativePath(root, dir)} in the Godot project is a link: assets are only written into the project's own folders");
            }
        }

        string file = Path.GetFullPath(Path.Combine(dir, Safe(asset) + ".glb"));
        return file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? file : throw new InvalidOperationException("unsafe asset name: " + asset);
    }

    /// <summary>The file as Godot names it: res://assets/asset_shelf/...</summary>
    public static string ResPath(string project, string file) => "res://" + Path.GetRelativePath(project, file).Replace('\\', '/');

    /// <summary>Places one asset: <paramref name="build"/> writes the .glb at the path it is given (in a hidden folder
    /// beside the destination, which Godot does not look into), and the finished file is moved in. Written is false,
    /// and nothing is built, when the file is already in the project. When the build fails nothing stays behind: not
    /// the half-made file, and not the folders made for it.</summary>
    public static async Task<(string File, bool Written)> PlaceAsync(string project, string pack, string asset, Func<string, Task> build)
    {
        string file = Destination(project, pack, asset);
        if (File.Exists(file) || Directory.Exists(file))
        {
            return (file, false);
        }

        string dir = Path.GetDirectoryName(file)!;
        var made = new List<string>();  // the folders this send makes, deepest first: taken away again when it fails
        for (string d = dir; !Directory.Exists(d); d = Path.GetDirectoryName(d)!)
        {
            made.Add(d);
        }

        string temp = Path.Combine(dir, $".{Path.GetFileNameWithoutExtension(file)}-{Guid.NewGuid():N}.partial");
        try
        {
            Directory.CreateDirectory(temp);
            await File.WriteAllBytesAsync(Path.Combine(temp, ".gdignore"), []).ConfigureAwait(false);  // Godot's own "do not import this folder"
            string built = Path.Combine(temp, Path.GetFileName(file));
            await build(built).ConfigureAwait(false);
            if (!File.Exists(built) || new FileInfo(built).Length == 0)
            {
                throw new InvalidOperationException($"{asset}: nothing was built");
            }

            File.Move(built, file, overwrite: false);  // one that appeared meanwhile is not replaced: this throws
            made.Clear();
            return (file, true);
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }

            foreach (string d in made.TakeWhile(d => Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()))
            {
                Directory.Delete(d);
            }
        }
    }

    /// <summary>Converts one asset with Blender and places it under <paramref name="asset"/> (a file name without its
    /// extension, see <see cref="Names"/>) in the pack's folder of the Godot project in the settings.</summary>
    public static Task<(string File, bool Written)> SendAsync(GroundworkSender.Part part, string asset, Settings settings, string blenderDir) =>
        PlaceAsync(settings.GodotProject, part.Item.Pack.Id, asset, glb => ToGlbAsync(part, glb, blenderDir, settings));

    private static async Task ToGlbAsync(GroundworkSender.Part part, string glb, string blenderDir, Settings settings)
    {
        string job = glb + ".job.json";  // in the hidden folder, which goes when the send ends
        await File.WriteAllTextAsync(job, JsonSerializer.Serialize(new { files = part.Files, textures = part.TexDir, unreal = part.Unreal, @out = glb })).ConfigureAwait(false);
        using var t = Log.Time("godot", $"{part.Item.Name}: to .glb");
        ProcessStartInfo psi = Run.Capped("6G", false, Run.Blender(settings), "-b", "--factory-startup", "--disable-autoexec", "-P", Path.Combine(blenderDir, "to_glb.py"), "--", job);
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        Process p;
        try
        {
            p = Process.Start(psi)!;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new InvalidOperationException($"Blender could not be started ({e.Message}): Send to Godot needs it to make the .glb");
        }

        using (p)
        using (Run.KillAfter(p, Run.BlenderTimeout, $"{part.Item.Name}: to .glb"))  // as every other Blender step: not for ever
        {
            Task<string> err = p.StandardError.ReadToEndAsync();
            string output = await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await p.WaitForExitAsync().ConfigureAwait(false);
            if (!output.Contains("ASSETSHELF_GLB", StringComparison.Ordinal) || !File.Exists(glb))
            {
                string why = (await err.ConfigureAwait(false)) + output;
                throw new InvalidOperationException($"{part.Item.Name}: the .glb export failed ({why[Math.Max(0, why.Length - 300)..].Trim()})");
            }
        }
    }
}
