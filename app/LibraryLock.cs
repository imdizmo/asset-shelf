using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace AssetShelf;

/// <summary>Someone else is changing the library: who, when known.</summary>
public sealed class LibraryBusyException(string message, LibraryLock.Holder? holder = null) : Exception(message)
{
    public LibraryLock.Holder? Holder { get; } = holder;
}

/// <summary>One writer at a time in a library: &lt;packs&gt;/.shelf-lock, the same file with the same rules as
/// tools/library_lock.py (read that first), so the app and the tools keep out of each other's way. The file is one
/// JSON object: host, pid, what, since (seconds since 1970). A lock left by a process that is gone (same computer, no
/// such pid) or older than a day is taken over. The tools the app starts while it holds the lock pass, because the
/// holder's pid goes down to them in SHELF_LOCK_PID.</summary>
public static class LibraryLock
{
    public const string Name = ".shelf-lock";
    public const string Env = "SHELF_LOCK_PID";
    public static readonly TimeSpan Stale = TimeSpan.FromHours(24);

    public sealed record Holder(string Host, int Pid, string What, double Since)
    {
        public DateTime When => DateTime.UnixEpoch.AddSeconds(Since).ToLocalTime();

        /// <summary>"index on tower since 14:05", with the day when that was not today.</summary>
        public override string ToString() =>
            $"{What} on {Host} since {When.ToString(When.Date == DateTime.Today ? "HH:mm" : "d MMM HH:mm", CultureInfo.InvariantCulture)}";
    }

    // the name Python's socket.gethostname() gives (Environment.MachineName cuts it at the first dot)
    private static string Host => System.Net.Dns.GetHostName();

    /// <summary>Who holds the library now, or null when it is free or the lock is stale.</summary>
    public static Holder? HolderOf(string packs)
    {
        if (Read(Path.Combine(packs, Name)) is not { } h || DateTime.UtcNow - DateTime.UnixEpoch.AddSeconds(h.Since) > Stale)
        {
            return null;
        }

        return h.Host == Host && !Alive(h.Pid) ? null : h;
    }

    /// <summary>Takes the library for <paramref name="what"/> until the result is disposed.
    /// Throws <see cref="LibraryBusyException"/> when someone else holds it, and an IOException when the packs folder
    /// cannot be written.</summary>
    public static IDisposable Take(string packs, string what)
    {
        string path = Path.Combine(packs, Name), host = Host;
        string me = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        Holder? h = HolderOf(packs);
        if (h is not null && h.Host == host && h.Pid.ToString(CultureInfo.InvariantCulture) == Environment.GetEnvironmentVariable(Env))
        {
            return new Held(null, host);  // started by the holder (or holding it already): its lock covers this
        }

        // a lock with this very process's pid, which holds none: left by an earlier run whose pid came round again,
        // or by a release that could not reach the folder
        if (h is not null && !(h.Host == host && h.Pid == Environment.ProcessId))
        {
            throw new LibraryBusyException($"the library is in use: {h}", h);
        }

        File.Delete(path);  // free or stale
        FileStream f;
        try
        {
            f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);  // fails when it is there again
        }
        catch (IOException) when (File.Exists(path))
        {
            throw new LibraryBusyException("the library was taken by another run just now", HolderOf(packs));
        }

        using (f)
        using (var w = new Utf8JsonWriter(f))
        {
            w.WriteStartObject();
            w.WriteString("host", host);
            w.WriteNumber("pid", Environment.ProcessId);
            w.WriteString("what", what);
            w.WriteNumber("since", (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds);
            w.WriteEndObject();
        }

        Environment.SetEnvironmentVariable(Env, me);  // the tools started from here inherit it
        return new Held(path, host);
    }

    private sealed class Held(string? path, string host) : IDisposable
    {
        private string? _path = path;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _path, null) is not { } p)
            {
                return;
            }

            Environment.SetEnvironmentVariable(Env, null);
            try
            {
                // only our own: after a day another run may have taken a lock it saw as stale
                if (Read(p) is { } h && h.Host == host && h.Pid == Environment.ProcessId)
                {
                    File.Delete(p);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write("library", $"could not let go of {p}: {e.Message}");  // a later Take sees it as our own leftover
            }
        }
    }

    /// <summary>The lock file as written, stale or not; null when there is none or it cannot be read as one.</summary>
    private static Holder? Read(string path)
    {
        try
        {
            using JsonDocument d = JsonDocument.Parse(File.ReadAllBytes(path));
            JsonElement r = d.RootElement;
            return new Holder(Text(r, "host"), checked((int)Number(r.GetProperty("pid"))), Text(r, "what"), Number(r.GetProperty("since")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or FormatException
            or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    private static string Text(JsonElement r, string key) =>
        r.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // a number, or text holding one (Python's float() and int() take both)
    private static double Number(JsonElement v) =>
        v.ValueKind == JsonValueKind.String ? double.Parse(v.GetString()!, CultureInfo.InvariantCulture) : v.GetDouble();

    private static bool Alive(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
