// The library on a phone (/m): packs, their assets, and the desktop app's own 3D viewer for the models of unpacked
// packs (app/Viewer/viewer.html, answered here with the same small API the app answers). Read only: texture fixes stay
// with the desktop app and the review page.
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AssetShelf;
using Microsoft.AspNetCore.Http;

namespace ShelfServer;

static class Phone
{
    static readonly object Gate = new();
    static (DateTime At, byte[] Json)? _packs;

    const string Csp = "default-src 'self' data: blob:; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self' data: blob:; img-src 'self' data: blob:";

    public static async Task Handle(Req req, Res res, string[] rest, string library, string store)
    {
        if (req.HttpMethod is not ("GET" or "HEAD"))
        {
            await Server.ErrorOut(res, 405, "The phone page only reads.");
            return;
        }

        switch (rest)
        {
            case []:
                await Resource(res, "phone/phone.html", "text/html; charset=utf-8");
                break;
            case ["view"]:
                await Resource(res, "phone/viewer.html", "text/html; charset=utf-8");
                break;
            case ["three.min.js"]:
                await Resource(res, "phone/three.min.js", "text/javascript; charset=utf-8", cache: true);
                break;
            case ["manifest.webmanifest"]:
                await Resource(res, "phone/manifest.webmanifest", "application/manifest+json", cache: true);
                break;
            case ["icon.png"]:
                await Resource(res, "phone/icon.png", "image/png", cache: true);
                break;
            case ["api", "packs"]:
                res.Headers["Cache-Control"] = "no-cache";
                res.StatusCode = 200;
                res.ContentType = "application/json; charset=utf-8";
                byte[] list = Packs(library, store);
                res.ContentLength64 = list.Length;
                await res.OutputStream.WriteAsync(list);
                break;
            case ["api", "model", var tok]:
                await Model(res, tok);
                break;
            case ["api", "pictures", var pack] when Server.PackDir(pack) is { } dir:
                res.StatusCode = 200;
                res.ContentType = "application/json; charset=utf-8";
                await res.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(ViewerData.PictureList(pack, dir)));
                break;
            case ["pack", var pack2, .. var file]:
                await Server.FileOut(req, res, Server.LibFile("packs", pack2, file));
                break;
            default:
                await Server.ErrorOut(res, 404, "There is nothing at this address.");
                break;
        }
    }

    // tok = "<pack>|<asset path as the pack's index names it>"; the model is <pack>/raw/<path>
    static async Task Model(Res res, string tok)
    {
        string[] two = tok.Split('|', 2);
        string ext = two.Length == 2 ? Path.GetExtension(two[1]).TrimStart('.').ToLowerInvariant() : "";
        string? file = two.Length == 2 && ext is "glb" or "gltf" or "obj" or "fbx" ? Server.LibFile("packs", two[0], ["raw", .. two[1].Split('/')]) : null;
        if (file is null)
        {
            await Server.ErrorOut(res, 404, "No such model in an unpacked pack.");
            return;
        }

        string packDir = Server.PackDir(two[0])!;
        string source = "raw/" + two[1];
        res.Headers["Cache-Control"] = "no-store";
        await Server.JsonOut(res, 200, new JsonObject
        {
            ["tok"] = tok,
            ["name"] = Path.GetFileNameWithoutExtension(file),
            ["url"] = "pack/" + Uri.EscapeDataString(two[0]) + "/" + string.Join('/', source.Split('/').Select(Uri.EscapeDataString)),
            ["ext"] = ext,
            ["pack"] = two[0],
            ["canFix"] = false,
            ["large"] = false,
            ["known"] = ViewerData.UnityMap(file, packDir),
            ["fixes"] = ViewerData.ReadFixes(packDir)[source]?.DeepClone() ?? new JsonObject(),
        });
    }

    /// <summary>[{id, title, seller, assets, models, cover}] of every indexed pack, kept a day in the store (reading 800
    /// index files over the network share takes a while).</summary>
    /// <remarks>An old list is answered at once while a new one is read in the background.</remarks>
    static byte[] Packs(string library, string store)
    {
        string cached = Path.Combine(store, "cache", "phone-packs.json");
        lock (Gate)
        {
            if (_packs is null && File.Exists(cached))
            {
                _packs = (File.GetLastWriteTimeUtc(cached), File.ReadAllBytes(cached));
            }

            if (_packs is { } p)
            {
                if (DateTime.UtcNow - p.At > TimeSpan.FromDays(1))
                {
                    Warm(library, store);
                }

                return p.Json;
            }
        }

        return Read(library, store);
    }

    static int _warming;

    /// <summary>Reads the pack list in the background (at start, and when it is a day old).</summary>
    public static void Warm(string library, string store)
    {
        if (library.Length > 0 && Interlocked.Exchange(ref _warming, 1) == 0)
        {
            _ = Task.Run(() =>
            {
                try { Read(library, store); }
                catch (Exception e) { Console.Error.WriteLine($"{DateTime.UtcNow:O} phone pack list: {e.Message}"); }
                finally { _warming = 0; }
            });
        }
    }

    static readonly object ReadGate = new();

    static byte[] Read(string library, string store)
    {
        string cached = Path.Combine(store, "cache", "phone-packs.json");
        lock (ReadGate)
        {
            if (_packs is { } fresh && DateTime.UtcNow - fresh.At < TimeSpan.FromDays(1))
            {
                return fresh.Json;  // made by another reader while this one waited
            }

            if (File.Exists(cached) && DateTime.UtcNow - File.GetLastWriteTimeUtc(cached) < TimeSpan.FromDays(1))
            {
                byte[] kept = File.ReadAllBytes(cached);  // a restart within the day reads nothing again
                lock (Gate)
                {
                    _packs = (File.GetLastWriteTimeUtc(cached), kept);
                }

                return kept;
            }

            var all = new JsonArray();
            string index = Path.Combine(library, "index");
            if (library.Length > 0 && Directory.Exists(index))
            {
                foreach (string d in Directory.EnumerateDirectories(index).Order(StringComparer.Ordinal))
                {
                    string id = Path.GetFileName(d);
                    try
                    {
                        var pack = File.Exists(Path.Combine(d, "pack.json")) ? JsonNode.Parse(File.ReadAllText(Path.Combine(d, "pack.json"))) : null;
                        int assets = 0, models = 0;
                        if (File.Exists(Path.Combine(d, "index.json")))
                        {
                            using var s = File.OpenRead(Path.Combine(d, "index.json"));
                            using var doc = JsonDocument.Parse(s);
                            if (doc.RootElement.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var a in list.EnumerateArray())
                                {
                                    assets++;
                                    if (a.TryGetProperty("source", out var src) && src.ValueEquals("raw") && a.TryGetProperty("format", out var f)
                                        && f.GetString() is "glb" or "gltf" or "obj" or "fbx")
                                    {
                                        models++;
                                    }
                                }
                            }
                        }

                        all.Add((JsonNode)new JsonObject
                        {
                            ["id"] = id,
                            ["title"] = pack?["title"]?.GetValueKind() == JsonValueKind.String ? pack["title"]!.GetValue<string>() : id,
                            ["seller"] = pack?["seller"]?.GetValueKind() == JsonValueKind.String ? pack["seller"]!.GetValue<string>() : "",
                            ["assets"] = assets,
                            ["models"] = models,
                            ["cover"] = File.Exists(Path.Combine(d, "cover.jpg")),
                        });
                    }
                    catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
                    {
                        all.Add((JsonNode)new JsonObject { ["id"] = id, ["title"] = id, ["seller"] = "", ["assets"] = 0, ["models"] = 0, ["cover"] = false });
                    }
                }
            }

            byte[] json = System.Text.Encoding.UTF8.GetBytes(all.ToJsonString());
            Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
            File.WriteAllBytes(cached + ".tmp", json);
            File.Move(cached + ".tmp", cached, overwrite: true);
            lock (Gate)
            {
                _packs = (DateTime.UtcNow, json);
            }

            return json;
        }
    }

    static async Task Resource(Res res, string name, string mime, bool cache = false)
    {
        await using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!;
        res.StatusCode = 200;
        res.ContentType = mime;
        res.ContentLength64 = s.Length;
        res.Headers["Cache-Control"] = cache ? "max-age=86400" : "no-cache";
        if (mime.StartsWith("text/html", StringComparison.Ordinal))
        {
            res.Headers.Append("Content-Security-Policy", Csp);  // a second policy beside the one every answer carries, not in its place
        }

        await s.CopyToAsync(res.OutputStream);
    }
}
