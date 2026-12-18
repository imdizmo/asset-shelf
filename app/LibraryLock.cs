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
/// JSON object: host, pid, what, since (seconds since 1970); while it works, the holder sets the file's time to now
/// every <see cref="Renew"/>. A lock is never taken from a holder that is alive: on the holder's own computer that is
/// its process (while there is one with that pid the lock holds, however old it is); from another computer the lock
/// is free only when neither "since" nor the file's time is within the last <see cref="Stale"/>. A file that does
/// not read as a lock, and stays so for a moment, is a leftover. The tools the app starts while it holds the lock
/// pass, because the holder's pid goes down to them in SHELF_LOCK_PID. Letting go deletes the file only while it
/// still names this program.</summary>
public static class LibraryLock
{
    public const string Name = ".shelf-lock";
    public const string Env = "SHELF_LOCK_PID";

    /// <summary>The time between two renewals by the holder (RENEW in the Python tool).</summary>
    public static readonly TimeSpan Renew = TimeSpan.FromSeconds(60);

    /// <summary>Another computer's lock that was not renewed for this long is free: sixty renewals missed (STALE in
    /// the Python tool).</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromHours(1);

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
        string path = Path.Combine(packs, Name);
        return Read(path).Holder is { } h && !IsStale(h, path) ? h : null;
    }

    /// <summary>Whether the lock in the file at <paramref name="path"/> is one nobody holds any more.</summary>
    private static bool IsStale(Holder h, string path)
    {
        if (h.Host == Host)
        {
            return !Alive(h.Pid);  // the process itself says it, however long it has been at work
        }

        double renewed = h.Since;
        try
        {
            // (a file that is gone meanwhile has a time long past: "since" then stands alone)
            renewed = Math.Max(renewed, (File.GetLastWriteTimeUtc(path) - DateTime.UnixEpoch).TotalSeconds);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds - renewed > Stale.TotalSeconds;
    }

    /// <summary>Takes the library for <paramref name="what"/> until the result is disposed, and renews the lock
    /// every <paramref name="renew"/> until then (<see cref="Renew"/> when not given; the checks give less).
    /// Throws <see cref="LibraryBusyException"/> when someone else holds it, and an IOException when the packs folder
    /// cannot be written.</summary>
    public static IDisposable Take(string packs, string what, TimeSpan? renew = null)
    {
        string path = Path.Combine(packs, Name), host = Host;
        string me = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var (read, text) = Read(path);
        Holder? h = read is not null && !IsStale(read, path) ? read : null;
        if (h is not null && h.Host == host && h.Pid.ToString(CultureInfo.InvariantCulture) == Environment.GetEnvironmentVariable(Env))
        {
            return new Held(null, renew ?? Renew);  // started by the holder (or holding it already): its lock covers this
        }

        // a lock with this very process's pid, which holds none: left by an earlier run whose pid came round again,
        // or by a release that could not reach the folder
        if (h is not null && !(h.Host == host && h.Pid == Environment.ProcessId))
        {
            throw new LibraryBusyException($"the library is in use: {h}", h);
        }

        if (text is not null)
        {
            // a leftover. Only the very file that was judged is taken away: a run that got there first has put its
            // own lock in that place by now, and that one is not a leftover
            if (Raw(path) != text)
            {
                throw new LibraryBusyException("the library was taken by another run just now", HolderOf(packs));
            }

            File.Delete(path);
        }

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

        if (!Mine(Raw(path)))
        {
            // between making the file and writing it, it was empty: another run may have taken it for a leftover
            throw new LibraryBusyException("the library was taken by another run just now", HolderOf(packs));
        }

        Environment.SetEnvironmentVariable(Env, me);  // the tools started from here inherit it
        return new Held(path, renew ?? Renew);
    }

    private sealed class Held : IDisposable
    {
        private readonly TimeSpan _every;
        private readonly Timer? _renewing;
        private string? _path;
        private bool _said;

        public Held(string? path, TimeSpan every)
        {
            _path = path;
            _every = every;
            if (path is not null)
            {
                // started only once the field is set: a first round that comes early must find it to ask for the next
                _renewing = new Timer(_ => RenewOnce(path), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _renewing.Change(every, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>The holder's side of "still there". Only ever its own lock: one that was taken over meanwhile
        /// (this computer slept, or could not reach the folder, for longer than <see cref="Stale"/>) is not
        /// touched, and is said once.</summary>
        private void RenewOnce(string path)
        {
            bool again = true;
            try
            {
                // no file, or one that cannot be read just now (a share that dropped out): the next round asks again
                if (Raw(path) is { Length: > 0 } text)
                {
                    if (Mine(text))
                    {
                        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);  // this computer's clock, like "since"
                    }
                    else
                    {
                        again = false;
                        Log.Write("library", $"the lock {path} is no longer this program's: it was not renewed for too long and another run took the library");
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // the next round tries again; where it never works, other computers see no renewals. (Not said when the
                // lock was let go while this round ran: its file is gone then.)
                if (!_said && Volatile.Read(ref _path) is not null)
                {
                    Log.Write("library", $"the lock {path} could not be renewed ({e.Message}): if this goes on for {Stale.TotalMinutes:0} minutes, a run on another computer will take the library");
                }

                _said = true;
            }

            try
            {
                if (again)
                {
                    _renewing?.Change(_every, Timeout.InfiniteTimeSpan);  // one at a time, however long a round takes
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _path, null) is not { } p)
            {
                return;
            }

            // a renewal that is running right now does no harm: all it does is set the time of a lock that is its own
            _renewing?.Dispose();
            Environment.SetEnvironmentVariable(Env, null);
            try
            {
                // only our own: another run may hold the library by now (see RenewOnce)
                if (Mine(Raw(p)))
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

    /// <summary>What the lock file holds: null when there is none, "" when it cannot be read.</summary>
    private static string? Raw(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>The lock that <paramref name="text"/> spells, or null when it is not one.</summary>
    private static Holder? Parse(string text)
    {
        try
        {
            using JsonDocument d = JsonDocument.Parse(text);
            JsonElement r = d.RootElement;
            return new Holder(Text(r, "host"), checked((int)Number(r.GetProperty("pid"))), Text(r, "what"), Number(r.GetProperty("since")));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>The lock in the file, stale or not, and the file's text: (null, null) when there is no file, (null,
    /// text) for a file that does not read as a lock. A lock that is being taken right now is an empty file for a
    /// moment, so a file is only given up as a leftover when it still does not read after a second.</summary>
    private static (Holder? Holder, string? Text) Read(string path)
    {
        for (int tries = 0; ; tries++)
        {
            string? text = Raw(path);
            Holder? h = text is { Length: > 0 } ? Parse(text) : null;
            if (h is not null || text is null || tries == 5)
            {
                return (h, text);
            }

            Thread.Sleep(200);
        }
    }

    private static bool Mine(string? text) =>
        text is { Length: > 0 } && Parse(text) is { } h && h.Host == Host && h.Pid == Environment.ProcessId;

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
