using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AssetShelf;

/// <summary>The live 3D view of the details pane: Viewer/viewer.html in the system's web view (WebView2, WebKitGTK),
/// served by a small server on 127.0.0.1 that only answers paths under a random key. The page loads the model file
/// itself (glTF/GLB, OBJ, FBX), with the pack's pictures; a texture chosen in it is written into the pack's
/// materials.fix.json, which every Blender step follows (asset_shelf_bridge.known_materials).</summary>
public static class Viewer3D
{
    public sealed record Model(string Tok, string Name, string Root, string File, string? Pack, string? PackDir, string? Source);

    private static readonly string[] Formats = [".glb", ".gltf", ".obj", ".fbx"];
    private static readonly string[] Pictures = [".png", ".jpg", ".jpeg", ".webp", ".tga"];
    private static readonly string[] Roles = ["base", "normal", "rough"];
    private static readonly ConcurrentDictionary<string, Model> Models = new();
    private static readonly object Gate = new();
    private static HttpListener? _http;
    private static string _key = "";
    private static int _port;
    private static NativeWebView? _pane;
    private static (string Pack, string Json)? _pictures;  // ponytail: the last pack's picture list only

    /// <summary>The system has a web view to show the page in (WebKitGTK on Linux; WebView2 comes with Windows 10/11).</summary>
    public static bool Available { get; } = !OperatingSystem.IsLinux()
        || NativeLibrary.TryLoad("libwebkit2gtk-4.1.so.0", out _);

    public static bool Takes(Item item) => item.Raw && Formats.Contains(Path.GetExtension(item.Path).ToLowerInvariant());

    public static Model ForRaw(Item item)
    {
        string rel = "raw/" + item.Path.Replace('\\', '/');
        return Add(new Model("", item.Name, item.Pack.FilesDir, rel, item.Pack.Id, item.Pack.FilesDir, rel));
    }

    /// <summary>A model exported elsewhere (an Unreal asset's FBX): its folder is served, nothing is saved.</summary>
    public static Model ForFile(Item item, string file)
    {
        string dir = Path.GetDirectoryName(file)!;
        return Add(new Model("", item.Name, dir, Path.GetFileName(file), null, dir, null));
    }

    private static Model Add(Model m)
    {
        string tok = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(m.Root + "|" + m.File)))[..16].ToLowerInvariant();
        m = m with { Tok = tok };
        if (Models.Count > 500)
        {
            Models.Clear();  // ponytail: tokens are cheap to make again; the open one is re-added below
        }

        Models[tok] = m;
        return m;
    }

    public static string Url(Model m)
    {
        Start();
        return $"http://127.0.0.1:{_port}/{_key}/viewer.html#{Uri.EscapeDataString(m.Tok)}";
    }

    /// <summary>The one web view of the details pane, showing <paramref name="m"/> (taken from its old place first).</summary>
    public static Control Pane(Model m)
    {
        _pane ??= new NativeWebView();
        if (_pane.Parent is Decorator d)
        {
            d.Child = null;
        }
        else if (_pane.Parent is Panel p)
        {
            p.Children.Remove(_pane);
        }

        // the page stays loaded between models (a new address that differs only after # is not followed): it is told
        string url = Url(m);
        if (_pane.Source?.AbsolutePath == new Uri(url).AbsolutePath)
        {
            _ = _pane.InvokeScript($"location.hash = {JsonSerializer.Serialize(m.Tok)}");
        }
        else
        {
            _pane.Source = new Uri(url);
        }

        return _pane;
    }

    /// <summary>The details pane shows something else: the page lets the model go (its textures hold memory).</summary>
    public static void Park()
    {
        if (_pane is { Parent: null })
        {
            _pane.Source = new Uri("about:blank");
        }
    }

    private static void Large(Model m) => Dispatcher.UIThread.Post(() =>
        new Window { Title = m.Name + " · Asset Shelf", Width = 1400, Height = 900, Content = new NativeWebView { Source = new Uri(Url(m)) } }.Show());

    private static void Start()
    {
        lock (Gate)
        {
            if (_http is not null)
            {
                return;
            }

            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            _key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _http = new HttpListener();
            _http.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _http.Start();
            _ = Task.Run(Loop);
        }
    }

    private static async Task Loop()
    {
        while (_http is { IsListening: true })
        {
            HttpListenerContext c;
            try
            {
                c = await _http.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Answer(c).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    Log.Write("viewer", e.Message);
                    try
                    {
                        await Send(c, 500, "application/json", JsonSerializer.Serialize(new { error = e.Message })).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // the page went away
                    }
                }
            });
        }
    }

    private static async Task Answer(HttpListenerContext c)
    {
        // only this app's page: our host name (no DNS rebinding) and the key in the path
        string path = c.Request.Url!.AbsolutePath;
        if (c.Request.Headers["Host"] != $"127.0.0.1:{_port}" || !path.StartsWith($"/{_key}/", StringComparison.Ordinal))
        {
            await Send(c, 404, "text/plain", "").ConfigureAwait(false);
            return;
        }

        string[] p = path[(_key.Length + 2)..].Split('/').Select(Uri.UnescapeDataString).ToArray();
        bool post = c.Request.HttpMethod == "POST";
        switch (p)
        {
            case ["viewer.html"] or ["three.min.js"]:
                await using (Stream s = typeof(Viewer3D).Assembly.GetManifestResourceStream("Viewer/" + p[0])!)
                {
                    await SendStream(c, s, p[0].EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" : "text/html; charset=utf-8").ConfigureAwait(false);
                }

                return;
            case ["api", "model", var tok] when Models.TryGetValue(tok, out Model? m):
                await Send(c, 200, "application/json", Describe(m).ToJsonString()).ConfigureAwait(false);
                return;
            case ["api", "pictures", var pack] when PackDir(pack) is { } dir:
                await Send(c, 200, "application/json", PictureList(pack, dir)).ConfigureAwait(false);
                return;
            case ["api", "fix"] when post:
                await Fix(c).ConfigureAwait(false);
                return;
            case ["api", "large", var tok] when post && Models.TryGetValue(tok, out Model? m):
                Large(m);
                await Send(c, 200, "application/json", "{}").ConfigureAwait(false);
                return;
            case ["pack", var pack, .. var rest] when PackDir(pack) is { } dir:
                await SendFile(c, dir, rest).ConfigureAwait(false);
                return;
            case ["m", var tok, .. var rest] when Models.TryGetValue(tok, out Model? m):
                await SendFile(c, m.Root, rest).ConfigureAwait(false);
                return;
            default:
                await Send(c, 404, "text/plain", "").ConfigureAwait(false);
                return;
        }
    }

    // a pack known from a model shown in this run (an exported model's folder goes by its token)
    private static string? PackDir(string pack) =>
        Models.Values.FirstOrDefault(m => (m.Pack ?? "x-" + m.Tok) == pack)?.PackDir;

    private static JsonObject Describe(Model m)
    {
        string full = Path.Combine(m.Root, m.File);
        var o = new JsonObject
        {
            ["tok"] = m.Tok,
            ["name"] = m.Name,
            ["url"] = "m/" + m.Tok + "/" + string.Join('/', m.File.Split('/').Select(Uri.EscapeDataString)),
            ["ext"] = Path.GetExtension(m.File).TrimStart('.').ToLowerInvariant(),
            ["pack"] = m.Pack ?? "x-" + m.Tok,
            ["canFix"] = m.Source is not null && Writable(m.PackDir!),
            ["known"] = m.PackDir is null ? new JsonObject() : UnityMap(full, m.PackDir),
            ["fixes"] = m.Source is null ? new JsonObject() : (ReadFixes(m.PackDir!)[m.Source]?.DeepClone() ?? new JsonObject()),
        };
        return o;
    }

    private static bool Writable(string dir)
    {
        string probe = Path.Combine(dir, ".asset-shelf-write-check");
        try
        {
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Unity's own materials for a model unpacked from a .unitypackage (materials.unity.json, as
    /// asset_shelf_bridge.unity_map reads it), with picture paths made relative to the pack folder.</summary>
    private static JsonObject UnityMap(string file, string packDir)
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
    private static string? Inside(string path, string dir)
    {
        string full = Path.GetFullPath(path);
        return full.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && Pictures.Contains(Path.GetExtension(full).ToLowerInvariant()) && File.Exists(full) ? full : null;
    }

    private static string PictureList(string pack, string dir)
    {
        if (_pictures is { } cached && cached.Pack == pack)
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

        string json = JsonSerializer.Serialize(list);
        _pictures = (pack, json);
        return json;
    }

    private static JsonObject ReadFixes(string packDir)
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

    /// <summary>A texture chosen in the page, into the pack's materials.fix.json ({model: {material: {role: picture}}},
    /// paths relative to the pack folder); an empty file takes it back.</summary>
    private static async Task Fix(HttpListenerContext c)
    {
        JsonObject? b = await JsonNode.ParseAsync(c.Request.InputStream).ConfigureAwait(false) as JsonObject;
        string tok = (string?)b?["tok"] ?? "", material = (string?)b?["material"] ?? "", role = (string?)b?["role"] ?? "", file = (string?)b?["file"] ?? "";
        if (!Models.TryGetValue(tok, out Model? m) || m.Source is null || m.PackDir is null
            || material.Length is 0 or > 200 || material.Any(char.IsControl) || !Roles.Contains(role)
            || (file.Length > 0 && Inside(Path.Combine(m.PackDir, file), m.PackDir) is null))
        {
            await Send(c, 400, "application/json", JsonSerializer.Serialize(new { error = "not a picture of this pack" })).ConfigureAwait(false);
            return;
        }

        JsonObject model;
        lock (Gate)
        {
            JsonObject all = ReadFixes(m.PackDir);
            if (all[m.Source] is not JsonObject mo)
            {
                mo = [];
                all[m.Source] = mo;
            }

            model = mo;
            if (model[material] is not JsonObject mat)
            {
                mat = [];
                model[material] = mat;
            }

            if (file.Length > 0)
            {
                mat[role] = file;
            }
            else
            {
                mat.Remove(role);
            }

            if (mat.Count == 0)
            {
                model.Remove(material);
            }

            if (model.Count == 0)
            {
                all.Remove(m.Source);
            }

            string path = Path.Combine(m.PackDir, "materials.fix.json");
            if (all.Count == 0)
            {
                File.Delete(path);
            }
            else
            {
                File.WriteAllText(path + ".tmp", all.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.Move(path + ".tmp", path, overwrite: true);
            }
        }

        Log.Write("viewer", $"{m.Name}: {material} {role} = {(file.Length > 0 ? file : "(taken back)")}");
        await Send(c, 200, "application/json", model.ToJsonString()).ConfigureAwait(false);
    }

    private static async Task SendFile(HttpListenerContext c, string root, string[] rest)
    {
        string full = Path.GetFullPath(Path.Combine([root, .. rest]));
        if (!full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(full))
        {
            await Send(c, 404, "text/plain", "").ConfigureAwait(false);
            return;
        }

        string type = Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gltf" => "model/gltf+json",
            ".glb" => "model/gltf-binary",
            ".obj" or ".mtl" => "text/plain",
            _ => "application/octet-stream",
        };
        await using FileStream s = File.OpenRead(full);
        await SendStream(c, s, type).ConfigureAwait(false);
    }

    private static async Task SendStream(HttpListenerContext c, Stream s, string type)
    {
        c.Response.ContentType = type;
        c.Response.Headers["Cache-Control"] = "no-store";
        // nothing from elsewhere: pack files are strangers' and name addresses of their own
        c.Response.Headers["Content-Security-Policy"] = "default-src 'self' data: blob:; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self' data: blob:; img-src 'self' data: blob:";
        await s.CopyToAsync(c.Response.OutputStream).ConfigureAwait(false);
        c.Response.Close();
    }

    private static async Task Send(HttpListenerContext c, int status, string type, string body)
    {
        c.Response.StatusCode = status;
        c.Response.ContentType = type;
        byte[] b = Encoding.UTF8.GetBytes(body);
        await c.Response.OutputStream.WriteAsync(b).ConfigureAwait(false);
        c.Response.Close();
    }
}
