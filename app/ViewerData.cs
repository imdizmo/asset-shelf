using System.Text.Json;
using System.Text.Json.Nodes;

namespace AssetShelf;

/// <summary>What the 3D viewer page asks about a pack: Unity's materials, saved fixes, the pack's pictures. Shared by
/// the desktop app (Viewer3D) and the team server's phone page (ShelfServer, Phone.cs), so both show the same.</summary>
public static class ViewerData
{
    public static readonly string[] Pictures = [".png", ".jpg", ".jpeg", ".webp", ".tga"];
    public static readonly string[] Roles = ["base", "normal", "rough"];
    private static (string Pack, string Json)? _pictures;  // ponytail: the last pack's picture list only

    /// <summary>Unity's own materials for a model unpacked from a .unitypackage (materials.unity.json, as
    /// asset_shelf_bridge.unity_map reads it), with picture paths made relative to the pack folder.</summary>
    public static JsonObject UnityMap(string file, string packDir)
    {
        var o = new JsonObject();
        string root = Path.GetFullPath(packDir) + Path.DirectorySeparatorChar;
        string? d = Path.GetDirectoryName(Path.GetFullPath(file));
        for (int i = 0; i < 12 && d is not null && (d + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.Ordinal); i++, d = Path.GetDirectoryName(d))
        {
            string map = Path.Combine(d, "materials.unity.json");
            if (!File.Exists(map))
            {
                continue;
            }

            JsonObject? u = JsonNode.Parse(File.ReadAllText(map)) as JsonObject;
            string rel = Path.GetRelativePath(d, file).Replace('\\', '/');
            foreach (JsonObject? part in new[] { u?["*"] as JsonObject, u?[rel] as JsonObject })
            {
                foreach (var (name, roles) in part ?? [])
                {
                    if (name == "@slots" && roles is JsonArray slots)
                    {
                        // Unity's prefab gives the mesh with this many slots other materials, slot by slot
                        o[name] = new JsonArray([.. slots.Take(64).Select(n => n?.GetValueKind() == JsonValueKind.String ? JsonValue.Create(n.GetValue<string>()) : null)]);
                        continue;
                    }

                    if (roles is not JsonObject r)
                    {
                        continue;
                    }

                    var mat = new JsonObject();
                    foreach (var (role, v) in r)
                    {
                        if (role == "color" && v is JsonArray)
                        {
                            mat[role] = v.DeepClone();
                        }
                        else if (Roles.Contains(role) && v?.GetValueKind() == JsonValueKind.String && Inside(Path.Combine(d, v.GetValue<string>()), d) is { } real)
                        {
                            mat[role] = Path.GetRelativePath(packDir, real).Replace('\\', '/');
                        }
                    }

                    o[name] = mat;
                }
            }

            break;
        }

        return o;
    }

    // a picture under dir, or null (the map and the page's requests come from strangers' packs)
    public static string? Inside(string path, string dir)
    {
        string full = Path.GetFullPath(path);
        return full.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && Pictures.Contains(Path.GetExtension(full).ToLowerInvariant()) && File.Exists(full) ? full : null;
    }

    public static string PictureList(string pack, string dir)
    {
        if (_pictures is { } cached && cached.Pack == pack)  // ponytail: a race only costs a second walk
        {
            return cached.Json;
        }

        var list = new List<string>();
        foreach (string f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
        {
            if (Pictures.Contains(Path.GetExtension(f).ToLowerInvariant()))
            {
                list.Add(Path.GetRelativePath(dir, f).Replace('\\', '/'));
                if (list.Count >= 20000)
                {
                    break;  // ponytail: no pack holds more pictures than this that anyone would scroll through
                }
            }
        }

        string json = new JsonArray([.. list.Select(p => (JsonNode?)JsonValue.Create(p))]).ToJsonString();  // no reflection: the server is trimmed
        _pictures = (pack, json);
        return json;
    }

    public static JsonObject ReadFixes(string packDir)
    {
        string f = Path.Combine(packDir, "materials.fix.json");
        try
        {
            return File.Exists(f) && JsonNode.Parse(File.ReadAllText(f)) is JsonObject o ? o : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
