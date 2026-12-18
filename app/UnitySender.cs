using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AssetShelf;

/// <summary>Puts an asset into a Unity project: the model and the textures its materials use, Unity materials for the
/// project's render pipeline (URP, HDRP or Built-in) wired by role, and the .meta files that make Unity import them
/// that way (normal maps as normal maps, data maps linear, the model's materials mapped onto ours). Never overwrites.</summary>
public static class UnitySender
{
    private static readonly string[] ModelExtensions = [".fbx", ".obj", ".blend", ".dae", ".3ds"];
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".tga", ".exr", ".tif", ".tiff", ".bmp", ".psd", ".hdr"];

    /// <summary>Only image files inside these folders may be copied: a .blend or FBX can point its images anywhere
    /// on disk (~/.ssh/...), and the Unity project may be shared. Symbolic links are resolved first.</summary>
    private static bool Allowed(string path, IEnumerable<string> roots)
    {
        try
        {
            string full = Path.GetFullPath(path);
            if (new FileInfo(full).ResolveLinkTarget(true) is { } target)
            {
                full = Path.GetFullPath(target.FullName);
            }

            return ImageExtensions.Contains(Path.GetExtension(full).ToLowerInvariant())
                && roots.Any(r => full.StartsWith(r, StringComparison.Ordinal));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static string Pipeline(string project)
    {
        string manifest = Path.Combine(project, "Packages", "manifest.json");
        string text = File.Exists(manifest) ? File.ReadAllText(manifest) : "";
        return text.Contains("render-pipelines.high-definition", StringComparison.Ordinal) ? "hdrp"
            : text.Contains("render-pipelines.universal", StringComparison.Ordinal) ? "urp" : "builtin";
    }

    /// <summary>Where an asset goes: &lt;folder&gt;/&lt;pack&gt;/&lt;asset&gt;/, or the pack's own folders under &lt;folder&gt;.</summary>
    public static string Destination(Item item, Settings s)
    {
        string root = Path.GetFullPath(Path.Combine(s.UnityProject, s.UnityFolder));
        if (!root.StartsWith(Path.GetFullPath(Path.Combine(s.UnityProject, "Assets")), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"the Unity folder must be inside Assets/ (is {s.UnityFolder})");
        }

        if (!s.UnityMirrorPack)
        {
            return Sender.NamedDir(root, item);
        }

        // the pack's own folders: /Game/A/B/SM_X -> <root>/A/B/SM_X/, raw files -> <root>/<pack>/<folders of the file>/
        string rel = item.Raw ? Path.Combine(item.Pack.Id, Path.GetDirectoryName(item.Path) ?? "", Path.GetFileNameWithoutExtension(item.Path))
            : item.Package.StartsWith("/Game/", StringComparison.Ordinal) ? item.Package["/Game/".Length..] : item.Name;
        string dir = Path.GetFullPath(Path.Combine(root, string.Join('/', rel.Replace('\\', '/').Split('/').Select(Safe))));
        return dir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? dir : throw new InvalidOperationException("unsafe path: " + rel);
    }

    private static string Safe(string s)
    {
        string t = System.Text.RegularExpressions.Regex.Replace(s, @"[^A-Za-z0-9_.-]", "_").Trim('.');
        return t.Length == 0 ? "_" : t;
    }

    /// <summary>What to say when the asset's folder is already in the Unity project with something in it (it is never
    /// replaced or deleted here: it may be the user's), or null when the send can go ahead.</summary>
    public static string? Occupied(string dest, string name, string where)
    {
        string[] top = Directory.Exists(dest) ? [.. Directory.EnumerateFileSystemEntries(dest).Select(e => Path.GetFileName(e))] : [];
        if (top.Length == 0)
        {
            return null;
        }

        if (top.Any(f => ModelExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()) && File.Exists(Path.Combine(dest, f))))
        {
            return $"{name}: already in Unity ({where}), left as it is";
        }

        // A send that failed part-way used to leave its folder behind with Textures/ and Materials/ and no model
        // (Unity adds a .meta beside each): only that is called a failed send, and even then deleting is the
        // user's call, since they may have moved the model away themselves. Anything else is not ours to judge: with
        // the pack's own folders, one asset's folder can hold another finished asset (a/tree.fbx and a/tree/leaf.fbx).
        bool failed = top.All(f => f is "Textures" or "Materials" or "Textures.meta" or "Materials.meta") && top.Any(f => f is "Textures" or "Materials");
        return failed
            ? $"{name}: {where} holds textures and materials but no model (an earlier send that failed?), left as it is: delete that folder if nothing in the project uses it, then send again"
            : $"{name}: {where} is already in the Unity project with other things in it, left as it is";
    }

    /// <summary>Sends one asset; returns a line for the status bar.</summary>
    public static async Task<string> SendAsync(Item item, IReadOnlyList<string> files, string? texDir, bool unreal, Settings settings, string blenderDir)
    {
        string dest = Destination(item, settings);
        string where = Path.GetRelativePath(settings.UnityProject, dest);
        if (Occupied(dest, item.Name, where) is { } taken)
        {
            return taken;
        }

        string[] models = [.. files.Where(f => ModelExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))];
        if (models.Length == 0)
        {
            return $"{item.Name}: Unity cannot import {Path.GetExtension(files.FirstOrDefault() ?? "")} files without a package (glTF needs glTFast)";
        }

        string pipeline = Pipeline(settings.UnityProject);
        string prep = Path.Combine(Path.GetDirectoryName(Sender.Outbox())!, "unity-prep", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(prep);
        try
        {
            using var step = Log.Time("unity", $"{item.Name}: {pipeline}, into {where}");
            string job = Path.Combine(prep, "job.json");
            await File.WriteAllTextAsync(job, JsonSerializer.Serialize(new { files = models, textures = texDir, unreal, @out = prep, pipeline })).ConfigureAwait(false);
            ProcessStartInfo psi = Run.Capped("6G", false, Run.Blender(settings), "-b", "--factory-startup", "--disable-autoexec", "-P", Path.Combine(blenderDir, "unity_prep.py"), "--", job);
            var (_, _, err) = await Run.ToEndAsync(psi, Run.BlenderTimeout, $"{item.Name}: materials for Unity").ConfigureAwait(false);
            if (!File.Exists(Path.Combine(prep, "unity_materials.json")))
            {
                throw new InvalidOperationException("material step failed: " + err[Math.Max(0, err.Length - 300)..]);
            }

            string[] roots = [.. new[] { texDir, item.Pack.FilesDir, prep }.OfType<string>()
                .Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)];
            using JsonDocument d = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(prep, "unity_materials.json")).ConfigureAwait(false));
            var (textures, n) = Place(d.RootElement, models, dest, roots, pipeline, unreal, item.Name);
            step.Then($"{item.Name}: {models.Length} model(s), {textures} textures, {n} materials ({pipeline}) into {where}");
            return $"{item.Name}: in Unity at {where} ({n} materials, {pipeline.ToUpperInvariant()})";
        }
        finally
        {
            Directory.Delete(prep, recursive: true);
        }
    }

    /// <summary>Builds the asset's folder at <paramref name="dest"/> from the material step's result
    /// (<paramref name="prepared"/>: unity_materials.json): the textures, a material each, the models and their .meta
    /// files. All of it is written into a folder beside the destination whose name starts with a dot (Unity does not
    /// import those) and moved into place in one step at the end. Anything going wrong on the way removes that folder,
    /// so the destination never holds half an asset that a later send would take for a finished one. Textures only
    /// from inside <paramref name="roots"/>.</summary>
    /// <returns>How many textures and materials were written.</returns>
    public static (int Textures, int Materials) Place(JsonElement prepared, IReadOnlyList<string> models, string dest, IReadOnlyList<string> roots, string pipeline, bool unreal, string label)
    {
        string parent = Path.GetDirectoryName(dest)!;
        string? made = null;  // the topmost folder this send has to create: taken away again if it fails
        for (string? a = parent; a is not null && !Directory.Exists(a); a = Path.GetDirectoryName(a))
        {
            made = a;
        }

        string stage = Path.Combine(parent, "." + Path.GetFileName(dest) + ".sending");
        try
        {
            if (Directory.Exists(stage))
            {
                Directory.Delete(stage, recursive: true);  // what a send that was killed left behind
            }

            Directory.CreateDirectory(Path.Combine(stage, "Textures"));
            Directory.CreateDirectory(Path.Combine(stage, "Materials"));

            // two files of one name in a folder: the later one gets _2, _3… (names compared without case, since a
            // Unity project also lives on Windows and macOS). A plain copy failed there, or one material file
            // silently replaced the other.
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string Free(string folder, string file)
            {
                string name = file;
                for (int i = 2; !taken.Add(folder + "/" + name); i++)
                {
                    name = $"{Path.GetFileNameWithoutExtension(file)}_{i}{Path.GetExtension(file)}";
                }

                return Path.Combine(stage, folder, name);
            }

            // source texture -> its guid in Unity; materials point at guids, so each gets its own picture whatever
            // the file ended up being called
            var copied = new Dictionary<string, string>(StringComparer.Ordinal);
            string Texture(string src, bool normal, bool linear)
            {
                if (copied.TryGetValue(src, out string? g))
                {
                    return g;
                }

                string to = Free("Textures", Path.GetFileName(src));
                File.Copy(src, to);
                g = NewGuid();
                File.WriteAllText(to + ".meta", TextureMeta(g, normal, linear && !normal, flipGreen: normal && unreal));
                return copied[src] = g;
            }

            var remap = new List<(string Name, string Guid)>();
            int n = 0;
            foreach (JsonElement m in prepared.GetProperty("materials").EnumerateArray())
            {
                string name = m.GetProperty("name").GetString() ?? $"Material{n}";
                string? S(string k)
                {
                    if (!m.TryGetProperty(k, out JsonElement v) || v.ValueKind != JsonValueKind.String || v.GetString() is not { } p || !File.Exists(p))
                    {
                        return null;
                    }

                    if (Allowed(p, roots))
                    {
                        return p;
                    }

                    Log.Write("unity", $"{label}: skipped {p}: not an image inside the pack or its exports");
                    return null;
                }
                string? baseTex = S("base") is { } b ? Texture(b, false, false) : null;
                string? normalTex = S("normal") is { } nm ? Texture(nm, true, true) : null;
                string? maskTex = S("mask") is { } mk ? Texture(mk, false, true) : null;
                string? emitTex = S("emission") is { } em ? Texture(em, false, false) : null;
                bool clip = m.TryGetProperty("alpha_clip", out JsonElement ac) && ac.ValueKind == JsonValueKind.True;
                string matGuid = NewGuid();
                string file = Free("Materials", Safe(name) + ".mat");
                File.WriteAllText(file, Material(name, pipeline, baseTex, normalTex, maskTex, emitTex, clip));
                File.WriteAllText(file + ".meta", $"fileFormatVersion: 2\nguid: {matGuid}\nNativeFormatImporter:\n  externalObjects: {{}}\n  mainObjectFileID: 2100000\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
                remap.Add((name, matGuid));
                n++;
            }

            foreach (string model in models)
            {
                string to = Free("", Path.GetFileName(model));
                File.Copy(model, to);
                File.WriteAllText(to + ".meta", ModelMeta(NewGuid(), remap));
            }

            if (Directory.Exists(dest))
            {
                Directory.Delete(dest);  // an empty folder; one that got files in the meantime makes this throw, and is kept
            }

            Directory.Move(stage, dest);
            return (copied.Count, n);
        }
        catch
        {
            try
            {
                if (Directory.Exists(stage))
                {
                    Directory.Delete(stage, recursive: true);
                }

                if (made is not null && Directory.Exists(made) && !Directory.EnumerateFiles(made, "*", SearchOption.AllDirectories).Any())
                {
                    Directory.Delete(made, recursive: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write("unity", $"{label}: could not clear {stage} after the failed send ({e.Message})");
            }

            throw;
        }
    }

    private static string NewGuid() => Guid.NewGuid().ToString("N");

    private static string TextureMeta(string guid, bool normal, bool linear, bool flipGreen) =>
        $"fileFormatVersion: 2\nguid: {guid}\nTextureImporter:\n  serializedVersion: 13\n  mipmaps:\n    sRGBTexture: {(linear || normal ? 0 : 1)}\n" +
        $"  bumpmap:\n    flipGreenChannel: {(flipGreen ? 1 : 0)}\n  textureType: {(normal ? 1 : 0)}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n";

    private static string ModelMeta(string guid, List<(string Name, string Guid)> remap)
    {
        var sb = new StringBuilder($"fileFormatVersion: 2\nguid: {guid}\nModelImporter:\n  serializedVersion: 22200\n");
        if (remap.Count == 0)
        {
            sb.Append("  externalObjects: {}\n");
        }
        else
        {
            sb.Append("  externalObjects:\n");
            foreach (var (name, g) in remap)
            {
                sb.Append($"  - first:\n      type: UnityEngine:Material\n      assembly: UnityEngine.CoreModule\n      name: {Yaml(name)}\n    second: {{fileID: 2100000, guid: {g}, type: 2}}\n");
            }
        }

        return sb.Append("  materials:\n    materialImportMode: 2\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n").ToString();
    }

    private static string Yaml(string s) => "'" + s.Replace("'", "''") + "'";

    private static string TexEnv(string prop, string? guid) =>
        $"    - {prop}:\n        m_Texture: {(guid is null ? "{fileID: 0}" : $"{{fileID: 2800000, guid: {guid}, type: 3}}")}\n        m_Scale: {{x: 1, y: 1}}\n        m_Offset: {{x: 0, y: 0}}\n";

    /// <summary>A material for the pipeline's Lit shader (Built-in: Standard), its maps and the keywords they need.</summary>
    private static string Material(string name, string pipeline, string? baseTex, string? normal, string? mask, string? emit, bool clip)
    {
        var keywords = new List<string>();
        var tex = new StringBuilder();
        var floats = new List<(string, float)>();
        string shader;
        string colorProp;
        switch (pipeline)
        {
            case "hdrp":
                shader = "{fileID: 4800000, guid: 6e4ae4064600d784cac1e41a9e6f2e59, type: 3}";
                colorProp = "_BaseColor";
                tex.Append(TexEnv("_BaseColorMap", baseTex)).Append(TexEnv("_NormalMap", normal)).Append(TexEnv("_MaskMap", mask)).Append(TexEnv("_EmissiveColorMap", emit));
                if (normal is not null) { keywords.AddRange(["_NORMALMAP", "_NORMALMAP_TANGENT_SPACE"]); }
                if (mask is not null) { keywords.Add("_MASKMAP"); floats.Add(("_Metallic", 1)); floats.Add(("_SmoothnessRemapMax", 1)); }
                if (emit is not null) { keywords.Add("_EMISSIVE_COLOR_MAP"); }
                if (clip) { keywords.Add("_ALPHATEST_ON"); floats.Add(("_AlphaCutoffEnable", 1)); floats.Add(("_AlphaCutoff", 0.5f)); }
                break;
            case "urp":
                shader = "{fileID: 4800000, guid: 933532a4fcc9baf4fa0491de14d08ed7, type: 3}";
                colorProp = "_BaseColor";
                tex.Append(TexEnv("_BaseMap", baseTex)).Append(TexEnv("_MainTex", baseTex)).Append(TexEnv("_BumpMap", normal)).Append(TexEnv("_MetallicGlossMap", mask)).Append(TexEnv("_EmissionMap", emit));
                if (normal is not null) { keywords.Add("_NORMALMAP"); }
                if (mask is not null) { keywords.Add("_METALLICSPECGLOSSMAP"); floats.Add(("_Smoothness", 1)); floats.Add(("_Metallic", 1)); }
                if (emit is not null) { keywords.Add("_EMISSION"); }
                if (clip) { keywords.Add("_ALPHATEST_ON"); floats.Add(("_AlphaClip", 1)); floats.Add(("_Cutoff", 0.5f)); }
                break;
            default:
                shader = "{fileID: 46, guid: 0000000000000000f000000000000000, type: 0}";
                colorProp = "_Color";
                tex.Append(TexEnv("_MainTex", baseTex)).Append(TexEnv("_BumpMap", normal)).Append(TexEnv("_MetallicGlossMap", mask)).Append(TexEnv("_EmissionMap", emit));
                if (normal is not null) { keywords.Add("_NORMALMAP"); }
                if (mask is not null) { keywords.Add("_METALLICGLOSSMAP"); floats.Add(("_GlossMapScale", 1)); }
                if (emit is not null) { keywords.Add("_EMISSION"); }
                if (clip) { keywords.Add("_ALPHATEST_ON"); floats.Add(("_Mode", 1)); floats.Add(("_Cutoff", 0.5f)); }
                break;
        }

        var sb = new StringBuilder("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n  serializedVersion: 8\n");
        sb.Append($"  m_ObjectHideFlags: 0\n  m_CorrespondingSourceObject: {{fileID: 0}}\n  m_PrefabInstance: {{fileID: 0}}\n  m_PrefabAsset: {{fileID: 0}}\n  m_Name: {Yaml(name)}\n  m_Shader: {shader}\n");
        sb.Append(keywords.Count == 0 ? "  m_ValidKeywords: []\n" : "  m_ValidKeywords:\n" + string.Concat(keywords.Select(k => $"  - {k}\n")));
        sb.Append("  m_InvalidKeywords: []\n  m_LightmapFlags: 4\n  m_EnableInstancingVariants: 0\n  m_DoubleSidedGI: 0\n  m_CustomRenderQueue: ").Append(clip ? "2450" : "-1").Append('\n');
        sb.Append("  stringTagMap: {}\n  disabledShaderPasses: []\n  m_SavedProperties:\n    serializedVersion: 3\n    m_TexEnvs:\n").Append(tex);
        sb.Append(floats.Count == 0 ? "    m_Floats: []\n" : "    m_Floats:\n" + string.Concat(floats.Select(f => $"    - {f.Item1}: {f.Item2.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n")));
        sb.Append($"    m_Colors:\n    - {colorProp}: {{r: 1, g: 1, b: 1, a: 1}}\n    - _EmissionColor: {{r: {(emit is null ? 0 : 1)}, g: {(emit is null ? 0 : 1)}, b: {(emit is null ? 0 : 1)}, a: 1}}\n");
        return sb.Append("  m_BuildTextureStacks: []\n  m_AllowLocking: 1\n").ToString();
    }
}
