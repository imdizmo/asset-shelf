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
/// JSON object: host, pid, what, since (seconds since 1970) and start (what tells the holder's process from a later
/// one with its pid; left out where it cannot be read); while it works, the holder sets the file's time to now
/// every <see cref="Renew"/>. A lock is never taken from a holder that is alive: on the holder's own computer that is
/// its process (while it runs the lock holds, however old it is; a process with that pid and another start is not
/// the holder; where the start is missing or cannot be compared, any process with that pid keeps the lock and the
/// message names the file to delete); from another computer the lock is free only when neither "since" nor the
/// file's time is within the last <see cref="Stale"/>. A file that does not read as a lock, and stays so for a
/// moment, is a leftover; one that is there and cannot be read is not (it may be a live holder's: busy, and nothing
/// is taken away). A leftover is taken over by one run at a time, which holds &lt;packs&gt;/.shelf-lock.take from
/// its last look at the leftover until its own lock is written. The tools the app starts while it holds the lock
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

    /// <summary>A .shelf-lock.take this old was left by a run that died while it took a leftover over (GUARD in the
    /// Python tool).</summary>
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    public sealed record Holder(string Host, int Pid, string What, double Since, string? Start = null)
    {
        /// <summary>The lock file, when "held" is no more than "some process here has that pid" (the lock does not
        /// say when its holder started, or that cannot be read here): the one to delete if no such job is running.
        /// Null when the holder is known to be there.</summary>
        public string? Unsure { get; init; }

        // (a "since" no calendar has reads as the first day there is)
        public DateTime When => Since is > -6e10 and < 2e11 ? DateTime.UnixEpoch.AddSeconds(Since).ToLocalTime() : DateTime.UnixEpoch;

        /// <summary>"index on tower since 14:05", with the day when that was not today, and with the way out when
        /// the holder may be no holder at all.</summary>
        public override string ToString() =>
            $"{What} on {Host} since {When.ToString(When.Date == DateTime.Today ? "HH:mm" : "d MMM HH:mm", CultureInfo.InvariantCulture)}"
            + (Unsure is null ? "" : $"; all that could be told is that a process numbered {Pid} exists: if no such job is running, delete {Unsure}");
    }

    // the name Python's socket.gethostname() gives (Environment.MachineName cuts it at the first dot)
    private static string Host => System.Net.Dns.GetHostName();

    /// <summary>Who holds the library now, or null when it is free or the lock is stale. Throws
    /// <see cref="LibraryBusyException"/> when the lock file is there and cannot be read.</summary>
    public static Holder? HolderOf(string packs)
    {
        string path = Path.Combine(packs, Name);
        return Read(path).Holder is { } h && !IsStale(h, path) ? Told(h, path) : null;
    }

    /// <summary>Whether the lock in the file at <paramref name="path"/> is one nobody holds any more.</summary>
    private static bool IsStale(Holder h, string path)
    {
        if (h.Host != Host)
        {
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

        if (h.Pid == Environment.ProcessId)
        {
            // this very program. It holds the lock while it says so to the tools it starts; a lock with its pid that
            // it does not hold was left by an earlier run whose pid came round again, or by a release that could not
            // reach the folder (the tools need no such rule: each of them ends with its run)
            return Environment.GetEnvironmentVariable(Env) != Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        }

        if (!Alive(h.Pid))
        {
            return true;
        }

        // A process with that pid is there, however long it has been at work. After a restart of the computer, or
        // once the pids have come round, it can be another program, and that one would hold the library for good:
        // the holder's own start, as it wrote it into the lock, tells the two apart.
        return h.Start is not null && StartOf(h.Pid) is { } now && now != h.Start;
    }

    /// <summary><paramref name="h"/>, a lock that holds, marked when that is no more than "some process here has
    /// that pid": always sure from another computer (there the renewals say it), here only when the holder's start
    /// is in the lock and can be compared.</summary>
    private static Holder Told(Holder h, string path) =>
        h.Host != Host || (h.Start is not null && StartOf(h.Pid) is not null) ? h : h with { Unsure = path };

    private static LibraryBusyException Unread(string path, Exception e) =>
        new($"the library lock {path} could not be read ({e.Message}), so it may be held. Try again; if it stays so and no job is running, delete that file");

    /// <summary>Takes the library for <paramref name="what"/> until the result is disposed, and renews the lock
    /// every <paramref name="renew"/> until then (<see cref="Renew"/> when not given; the checks give less).
    /// Throws <see cref="LibraryBusyException"/> when someone else holds it, and an IOException when the packs folder
    /// cannot be written.</summary>
    public static IDisposable Take(string packs, string what, TimeSpan? renew = null)
    {
        string path = Path.Combine(packs, Name);
        DateTime when = Time(path);  // before it is read: a lock renewed or put there after this is not the file that was judged
        var (read, text) = Read(path);
        if (read is not null && !IsStale(read, path))
        {
            if (read.Host == Host && read.Pid.ToString(CultureInfo.InvariantCulture) == Environment.GetEnvironmentVariable(Env))
            {
                return new Held(null, renew ?? Renew);  // started by the holder (or holding it already): its lock covers this
            }

            Holder h = Told(read, path);
            throw new LibraryBusyException($"the library is in use: {h}", h);
        }

        if (text is null)
        {
            Write(packs, path, what);
        }
        else
        {
            // a leftover. One run at a time takes one over, and only the very file that was judged is taken away: a
            // run that got there first has put its own lock in that place by now, and that one is not a leftover
            using (Taking(path))
            {
                bool same;
                try
                {
                    same = Raw(path) == text && Time(path) == when;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw Unread(path, e);
                }

                if (!same)
                {
                    throw new LibraryBusyException("the library was taken by another run just now", HolderOf(packs));
                }

                File.Delete(path);
                Write(packs, path, what);
            }
        }

        Environment.SetEnvironmentVariable(Env, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));  // the tools started from here inherit it
        return new Held(path, renew ?? Renew);
    }

    /// <summary>Puts this program's lock at <paramref name="path"/>; busy when a file is there already.</summary>
    private static void Write(string packs, string path, string what)
    {
        string? start = StartOf(Environment.ProcessId);  // asked first: the file is empty from the moment it is made until it is written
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
            w.WriteString("host", Host);
            w.WriteNumber("pid", Environment.ProcessId);
            w.WriteString("what", what);
            w.WriteNumber("since", (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds);
            if (start is not null)
            {
                w.WriteString("start", start);
            }

            w.WriteEndObject();
        }

        if (!Own(path))
        {
            // between making the file and writing it, it was empty: another run may have taken it for a leftover
            throw new LibraryBusyException("the library was taken by another run just now", HolderOf(packs));
        }
    }

    /// <summary>Held by the one run that takes a leftover lock over, from its last look at the leftover until its own
    /// lock is written: &lt;lock&gt;.take, made the way a lock is (it fails when the file is there). Without it two
    /// runs that judged the same leftover could each take away what stood there and put their own lock down, the
    /// second one removing the first one's. A guard older than <see cref="Guard"/> was left by a run that died right
    /// here. Busy when another run holds it.</summary>
    private static IDisposable Taking(string path)
    {
        string guard = path + ".take";
        for (int tries = 0; ; tries++)
        {
            try
            {
                new FileStream(guard, FileMode.CreateNew, FileAccess.Write, FileShare.Read).Dispose();
                break;
            }
            catch (IOException) when (tries == 0 && DateTime.UtcNow - Time(guard) > Guard)
            {
                try
                {
                    File.Delete(guard);  // (one that is gone by now has a time long past as well: asked once more)
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
            catch (IOException) when (File.Exists(guard))
            {
                throw new LibraryBusyException("the library is being taken by another run just now");
            }
        }

        var taken = new Taken(guard, DateTime.UtcNow);
        try
        {
            File.SetLastWriteTimeUtc(guard, taken.Began);  // this computer's clock, not the file server's
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return taken;
    }

    private sealed record Taken(string Where, DateTime Began) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                // only our own: after that long another run may have taken it for a dead run's and put its own there
                if (DateTime.UtcNow - Began < Guard / 2)
                {
                    File.Delete(Where);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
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
                // (no file: the next round asks again; so it does for one that cannot be read just now, below)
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
                // only our own: another run may hold the library by now (see RenewOnce). One that cannot be read is
                // not known to be ours: it stays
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

    /// <summary>What the lock file holds: null when there is none. An IOException or UnauthorizedAccessException
    /// when it is there and cannot be read.</summary>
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
    }

    /// <summary>Whether the lock file names this program. No when that cannot be read: only a lock known to be ours
    /// is ours.</summary>
    private static bool Own(string path)
    {
        try
        {
            return Mine(Raw(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The file's time (one long past when there is no file, or no telling).</summary>
    private static DateTime Time(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>The lock that <paramref name="text"/> spells, or null when it is not one.</summary>
    private static Holder? Parse(string text)
    {
        try
        {
            using JsonDocument d = JsonDocument.Parse(text);
            JsonElement r = d.RootElement;
            return new Holder(Text(r, "host"), checked((int)Number(r.GetProperty("pid"))), Text(r, "what"), Number(r.GetProperty("since")),
                Text(r, "start") is { Length: > 0 } start ? start : null);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>The lock in the file, stale or not, and the file's text: (null, null) when there is no file, (null,
    /// text) for a file that does not read as a lock. A lock that is being taken right now is an empty file for a
    /// moment, so a file is only given up as a leftover when it still does not read after a second. A file that
    /// cannot be read gets the same second (a share that drops out for a moment) and then is busy: never a
    /// leftover.</summary>
    private static (Holder? Holder, string? Text) Read(string path)
    {
        for (int tries = 0; ; tries++)
        {
            try
            {
                string? text = Raw(path);
                Holder? h = text is { Length: > 0 } ? Parse(text) : null;
                if (h is not null || text is null || tries == 5)
                {
                    return (h, text);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (tries == 5)
                {
                    throw Unread(path, e);
                }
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

    /// <summary>What tells the process with that pid from an earlier or a later one with the same pid, or null where
    /// it cannot be read: the same text as _start in the Python tool gives for the same process. Linux: the id of
    /// this start of the computer and the process's start time as the kernel counts it (field 22 of
    /// /proc/&lt;pid&gt;/stat; not Process.StartTime, which is worked out from the clock). Windows: the process's
    /// creation time as a FILETIME.</summary>
    private static string? StartOf(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                string stat = File.ReadAllText($"/proc/{pid}/stat");  // "pid (name) state ...": the name may hold anything
                string ticks = stat[(stat.LastIndexOf(')') + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[19];
                return $"{File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim()}:{long.Parse(ticks, CultureInfo.InvariantCulture)}";
            }

            if (OperatingSystem.IsWindows())
            {
                using Process p = Process.GetProcessById(pid);
                return p.StartTime.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or FormatException
            or OverflowException or IndexOutOfRangeException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
        }

        return null;
    }
}
