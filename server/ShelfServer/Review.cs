// The model review page (/review): a teammate turns models around in 3D and leaves notes on them, pinned to a spot
// or about the whole model; whoever fixes the models reads the notes over the same address and answers them.
// Models are GLB files put in <store>/review/models/<set>/<name>.glb by the owner (rsync, by hand: nothing uploads
// them). Notes are kept in <store>/review/notes.json. Members read and write; observers only read. A note's author,
// the owner and admins change its text or delete it; any member answers it or marks it done.
// A set with a review.json of {"verdicts": true, "about": "..."} is one to pick from: each model gets a verdict
// (keep, drop or maybe; the last one given counts), kept in <store>/review/verdicts.json.
// "private": true in review.json: only the owner sees the set, its models, notes and verdicts (/review/packs is the
// page for those; /review shows the rest).
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ShelfServer;

public static partial class Review
{
    const int MaxText = 4000, MaxNotes = 5000, MaxReplies = 50;
    static readonly Lock Gate = new();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_ .()-]{0,119}$")]
    private static partial Regex NameRule();

    [GeneratedRegex("^[0-9a-f]{12}$")]
    private static partial Regex IdRule();

    static string Root => Path.Combine(Server.Store, "review");
    static string Models => Path.Combine(Root, "models");
    static string NotesFile => Path.Combine(Root, "notes.json");
    static string VerdictsFile => Path.Combine(Root, "verdicts.json");

    public static async Task Handle(Req req, Res res, string[] rest, Who who, string role)
    {
        bool get = req.HttpMethod is "GET" or "HEAD";
        bool write = role != "observer";
        bool Can(string? set) => set is not null && (role == "owner" || !Private(set));
        switch (req.HttpMethod, rest)
        {
            case (_, []) when get:
            case (_, ["packs"]) when get:
                await Resource(res, "review.html", "text/html; charset=utf-8");
                break;
            case (_, ["model-viewer.min.js"]) when get:
                await Resource(res, "model-viewer.min.js", "text/javascript; charset=utf-8", cache: true);
                break;
            case (_, ["models"]) when get:
                await Server.JsonOut(res, 200, ListModels(role == "owner"));
                break;
            case (_, ["models", var set, var file]) when get && NameRule().IsMatch(set) && file.EndsWith(".glb") && NameRule().IsMatch(file):
                string path = Path.Combine(Models, set, file);
                await Server.FileOut(req, res, File.Exists(path) && Can(set) ? path : null);
                break;
            case (_, ["verdicts"]) when get:
                res.Headers["Cache-Control"] = "no-store";
                var seen = LoadVerdicts();
                foreach (var k in seen.Select(kv => kv.Key).Where(k => !Can(k.Split('/')[0])).ToList())
                {
                    seen.Remove(k);
                }

                await Server.JsonOut(res, 200, seen);
                break;
            case ("POST", ["verdicts"]) when !write:
                await Server.ErrorOut(res, 403, "Observers can look, not write.");
                break;
            case ("POST", ["verdicts"]) when req.Headers["X-Jatify"] == "1":
                await Verdict(req, res, who, Can);
                break;
            case (_, ["notes"]) when get:
                res.Headers["Cache-Control"] = "no-store";
                await Server.JsonOut(res, 200, new JsonArray(Load().Where(n => Can(n?["set"]?.GetValue<string>())).Select(n => n!.DeepClone()).ToArray()));
                break;
            case ("POST", ["notes"]) when !write:
            case ("POST", ["notes", _]) when !write:
            case ("DELETE", ["notes", _]) when !write:
                await Server.ErrorOut(res, 403, "Observers can look, not write.");
                break;
            case ("POST", _) or ("DELETE", _) when req.Headers["X-Jatify"] != "1":
                await Server.ErrorOut(res, 400, "Changes need the header X-Jatify: 1.");
                break;
            case ("POST", ["notes"]):
                await Add(req, res, who, Can);
                break;
            case ("POST", ["notes", var id]) when IdRule().IsMatch(id):
                await Change(req, res, id, who, role, Can);
                break;
            case ("DELETE", ["notes", var id2]) when IdRule().IsMatch(id2):
                await Delete(res, id2, who, role, Can);
                break;
            default:
                await Server.ErrorOut(res, 404, "There is nothing at this address.");
                break;
        }
    }

    static async Task Resource(Res res, string name, string mime, bool cache = false)
    {
        await using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("review/" + name)!;
        res.StatusCode = 200;
        res.ContentType = mime;
        res.ContentLength64 = s.Length;
        res.Headers["Cache-Control"] = cache ? "max-age=86400" : "no-cache";
        await s.CopyToAsync(res.OutputStream);
    }

    /// <summary>Fails closed: a review.json that is there but cannot be read counts as private; only no file means shared.</summary>
    static bool Private(string set)
    {
        string f = Path.Combine(Models, set, "review.json");
        if (!File.Exists(f))
        {
            return false;
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(f))?["private"]?.GetValueKind() == JsonValueKind.True;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    static JsonArray ListModels(bool owner)
    {
        var list = new JsonArray();
        if (!Directory.Exists(Models))
        {
            return list;
        }

        foreach (var dir in new DirectoryInfo(Models).EnumerateDirectories().Where(d => NameRule().IsMatch(d.Name)).OrderBy(d => d.Name))
        {
            JsonNode? about = null;
            try
            {
                about = JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "review.json")));
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
            }

            bool verdicts = about?["verdicts"]?.GetValueKind() == JsonValueKind.True;
            bool priv = Private(dir.Name);
            if (priv && !owner)
            {
                continue;
            }

            string? text = about?["about"]?.GetValueKind() == JsonValueKind.String ? about["about"]!.GetValue<string>() : null;
            foreach (var f in dir.EnumerateFiles("*.glb").Where(f => NameRule().IsMatch(f.Name)).OrderBy(f => f.Name))
            {
                list.Add(new JsonObject { ["set"] = dir.Name, ["model"] = Path.GetFileNameWithoutExtension(f.Name), ["size"] = f.Length, ["verdicts"] = verdicts, ["about"] = text, ["private"] = priv });
            }
        }

        return list;
    }

    static JsonArray Load()
    {
        lock (Gate)
        {
            return File.Exists(NotesFile) ? JsonNode.Parse(File.ReadAllText(NotesFile)) as JsonArray ?? [] : [];
        }
    }

    static JsonObject LoadVerdicts()
    {
        lock (Gate)
        {
            return File.Exists(VerdictsFile) ? JsonNode.Parse(File.ReadAllText(VerdictsFile)) as JsonObject ?? [] : [];
        }
    }

    /// <summary>{set, model, verdict: keep|drop|maybe, or "" to take it back}.</summary>
    static async Task Verdict(Req req, Res res, Who who, Func<string?, bool> can)
    {
        var body = await Server.ReadJson(req, 4 << 10) as JsonObject;
        string? Str(string k) => body?[k]?.GetValueKind() == JsonValueKind.String ? body[k]!.GetValue<string>() : null;
        string? set = Str("set"), model = Str("model"), verdict = Str("verdict");
        if (set is null || model is null || !NameRule().IsMatch(set) || !NameRule().IsMatch(model + ".glb") || verdict is not ("keep" or "drop" or "maybe" or ""))
        {
            await Server.ErrorOut(res, 400, "Send set, model and verdict (keep, drop, maybe, or empty to take it back).");
            return;
        }

        if (!File.Exists(Path.Combine(Models, set, model + ".glb")) || !can(set))
        {
            await Server.ErrorOut(res, 404, "There is no such model to judge.");  // so the verdicts stay as many as the models
            return;
        }

        JsonNode answer;
        lock (Gate)
        {
            var all = LoadVerdicts();
            string key = set + "/" + model;
            if (verdict == "")
            {
                all.Remove(key);
            }
            else
            {
                all[key] = new JsonObject { ["verdict"] = verdict, ["by"] = who.Name, ["at"] = Now };
            }

            Directory.CreateDirectory(Root);
            string tmp = VerdictsFile + ".tmp";
            File.WriteAllText(tmp, all.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, VerdictsFile, overwrite: true);
            var mine = (JsonObject)all.DeepClone();
            foreach (var k in mine.Select(kv => kv.Key).Where(k => !can(k.Split('/')[0])).ToList())
            {
                mine.Remove(k);   // the answer lists only what this person may see, as GET /review/verdicts does
            }

            answer = mine;
        }

        await Server.JsonOut(res, 200, answer);
    }

    static void Save(JsonArray notes)
    {
        Directory.CreateDirectory(Root);
        string tmp = NotesFile + ".tmp";
        File.WriteAllText(tmp, notes.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, NotesFile, overwrite: true);
    }

    static string? Text(JsonNode? n) => n?.GetValueKind() == JsonValueKind.String && n.GetValue<string>().Trim() is { Length: > 0 and <= MaxText } t ? t : null;

    static JsonArray? Vec(JsonNode? n) =>
        n is JsonArray { Count: 3 } a && a.All(x => x?.GetValueKind() == JsonValueKind.Number) ? new JsonArray(a.Select(x => (JsonNode?)x!.GetValue<double>()).ToArray()) : null;

    static string Now => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

    static async Task Add(Req req, Res res, Who who, Func<string?, bool> can)
    {
        var body = await Server.ReadJson(req, 64 << 10) as JsonObject;
        string? set = body?["set"]?.GetValueKind() == JsonValueKind.String ? body["set"]!.GetValue<string>() : null;
        string? model = body?["model"]?.GetValueKind() == JsonValueKind.String ? body["model"]!.GetValue<string>() : null;
        string? text = Text(body?["text"]);
        if (set is null || model is null || !NameRule().IsMatch(set) || !NameRule().IsMatch(model + ".glb") || text is null)
        {
            await Server.ErrorOut(res, 400, $"A note needs set, model and text (1 to {MaxText} characters).");
            return;
        }

        if (!can(set))
        {
            await Server.ErrorOut(res, 404, "There is no such model.");
            return;
        }

        var note = new JsonObject
        {
            ["id"] = Convert.ToHexString(Guid.NewGuid().ToByteArray())[..12].ToLowerInvariant(),
            ["set"] = set, ["model"] = model, ["text"] = text,
            ["position"] = Vec(body!["position"]), ["normal"] = Vec(body["normal"]),
            ["orbit"] = body["orbit"]?.GetValueKind() == JsonValueKind.String ? body["orbit"]!.GetValue<string>()[..Math.Min(200, body["orbit"]!.GetValue<string>().Length)] : null,
            ["author"] = who.Name, ["login"] = who.Login, ["at"] = Now, ["status"] = "open", ["replies"] = new JsonArray(),
        };
        lock (Gate)
        {
            var notes = Load();
            if (notes.Count >= MaxNotes)
            {
                note = null;
            }
            else
            {
                notes.Add(note);
                Save(notes);
            }
        }

        if (note is null)
        {
            await Server.ErrorOut(res, 409, $"The review holds {MaxNotes} notes already: delete old ones first.");
            return;
        }

        await Server.JsonOut(res, 201, note.DeepClone());
    }

    /// <summary>{text?} by its author, the owner or an admin; {status?: open|done|wontfix, reply?} by any member.</summary>
    static async Task Change(Req req, Res res, string id, Who who, string role, Func<string?, bool> can)
    {
        var body = await Server.ReadJson(req, 64 << 10) as JsonObject;
        string? status = body?["status"]?.GetValueKind() == JsonValueKind.String ? body["status"]!.GetValue<string>() : null;
        string? text = body?["text"] is null ? null : Text(body["text"]);
        string? reply = body?["reply"] is null ? null : Text(body["reply"]);
        if (body is null || (status is not null && status is not ("open" or "done" or "wontfix")) || (body["text"] is not null && text is null)
            || (body["reply"] is not null && reply is null) || (status ?? text ?? reply) is null)
        {
            await Server.ErrorOut(res, 400, "Send text, status (open, done or wontfix) or reply.");
            return;
        }

        (int code, string msg, JsonNode? done) = (404, "No such note.", null);
        lock (Gate)
        {
            var notes = Load();
            if (notes.FirstOrDefault(n => n?["id"]?.GetValue<string>() == id) is JsonObject note && can(note["set"]?.GetValue<string>()))
            {
                bool mine = note["login"]?.GetValue<string>() == who.Login || role is "owner" or "admin";
                if (text is not null && !mine)
                {
                    (code, msg) = (403, "Only the note's author, the owner or an admin change its text.");
                }
                else if (reply is not null && (note["replies"] as JsonArray)?.Count >= MaxReplies)
                {
                    (code, msg) = (409, "This note has as many answers as it can hold.");
                }
                else
                {
                    if (text is not null)
                    {
                        note["text"] = text;
                    }

                    if (status is not null)
                    {
                        note["status"] = status;
                        note["statusBy"] = who.Name;
                    }

                    if (reply is not null)
                    {
                        (note["replies"] as JsonArray ?? (JsonArray)(note["replies"] = new JsonArray())).Add(new JsonObject { ["author"] = who.Name, ["text"] = reply, ["at"] = Now });
                    }

                    note["changed"] = Now;
                    Save(notes);
                    (code, done) = (200, note.DeepClone());
                }
            }
        }

        await (done is null ? Server.ErrorOut(res, code, msg) : Server.JsonOut(res, 200, done));
    }

    static async Task Delete(Res res, string id, Who who, string role, Func<string?, bool> can)
    {
        (int code, string msg) = (404, "No such note.");
        lock (Gate)
        {
            var notes = Load();
            if (notes.FirstOrDefault(n => n?["id"]?.GetValue<string>() == id) is JsonObject note && can(note["set"]?.GetValue<string>()))
            {
                if (note["login"]?.GetValue<string>() != who.Login && role is not ("owner" or "admin"))
                {
                    (code, msg) = (403, "Only the note's author, the owner or an admin delete it.");
                }
                else
                {
                    notes.Remove(note);
                    Save(notes);
                    (code, msg) = (200, "");
                }
            }
        }

        await (code == 200 ? Server.JsonOut(res, 200, new JsonObject { ["deleted"] = id }) : Server.ErrorOut(res, code, msg));
    }
}
