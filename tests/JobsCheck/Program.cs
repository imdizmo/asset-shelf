// Checks the app's library jobs without a library, a window or the network. Run by tests/jobs-check.sh:
//   JobsCheck <scratch folder> scope|plain      (scope: the tools run in a systemd scope; plain: started directly)
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using AssetShelf;

// takes the library as a tool does and holds it until its input closes; code 3 when it is busy (the tools' contract)
const string Hold = "try:\n    with L.held(d, 'tool'):\n        print('held', flush=True)\n        sys.stdin.read()\nexcept L.Busy as e:\n    print(e)\n    sys.exit(3)";
string scratch = Path.Combine(args[0], args[1]);
Directory.CreateDirectory(scratch);
bool scope = args[1] == "scope";
var settings = new Settings();
string tools = settings.Tools, python = Run.Python(settings);
Check(File.Exists(Path.Combine(tools, "library_lock.py")), "the tools folder is found");
var started = new List<int>();
try
{
    Lines();
    Plan();
    CutOff();
    Locks();
    await Stop();
    Console.WriteLine($"jobs check ({args[1]}): all passed");
    return 0;
}
catch (InvalidOperationException e)
{
    Console.Error.WriteLine(e.Message);  // the FAIL line
    return 1;
}
finally
{
    foreach (int pid in started.Where(Alive))
    {
        Process.GetProcessById(pid).Kill();
    }
}

// ---- what the app reads from the tools' lines ----
void Lines()
{
    var d = new DownloadLines();
    foreach (string l in new[]
    {
        "12:00:01 3 new, 0 updated, 9 up to date", "12:00:02 DOWNLOAD Stone Walls", "12:00:09 DOWNLOAD Odd: Name", "12:00:10 FAIL Odd: Name: a file failed its check",
        "12:00:11 DOWNLOAD Old Barn",
    })
    {
        d.Add(l);
    }

    Check(d.Finished.SequenceEqual(["Stone Walls"]), "a pack is finished when the next one starts; the one going at a stop is not");
    Check(d.Failed.Count == 1 && d.Failed[0] == ("Odd: Name", "a file failed its check"), "a failed download keeps its title and its reason");
    d.Add("12:00:20 SYNC DONE 2 downloaded, 1 failed");
    Check(d.Finished.SequenceEqual(["Stone Walls", "Old Barn"]) && d.Last.StartsWith("SYNC DONE", StringComparison.Ordinal), "the run's end finishes the last pack");

    var i = new IndexLines();
    foreach (string l in new[] { "12:01:00 START Stone_Walls_ab12cd unreal", "12:01:05 DONE  Stone_Walls_ab12cd 5s", "12:01:06 START My Own Pack raw", "12:01:09 FAIL  My Own Pack 3s" })
    {
        i.Add(l);
    }

    Check(i.Done.SequenceEqual(["Stone_Walls_ab12cd"]) && i.Failed.SequenceEqual(["My Own Pack"]) && i.Total is null, "indexed and failed packs by folder; no total before the end");
    i.Add("12:01:10 INDEX LIBRARY DONE 1 indexed, 1 failed");
    Check(i.Total == (1, 1), "the index run's own count");
    string[] asked = ["Stone_Walls_ab12cd", "My Own Pack", "Nothing In It"];
    Check(i.Again(asked, early: false).SequenceEqual(["My Own Pack"]), "a pack that failed to index is asked again; an indexed one and one the whole run passed over are not");
    Check(i.Again(asked, early: true).SequenceEqual(["My Own Pack", "Nothing In It"]), "after an index run that was cut off, every pack that is not done is asked again");
    Check(FabSync.Text("no time here") == "no time here" && FabSync.Text("12:01:10 x") == "x", "the time is taken off a line");
}

// ---- the failure report (--failed) and the plan after a download ----
void Plan()
{
    string failed = Path.Combine(scratch, "failed.json"), plan = Path.Combine(scratch, "plan.json");
    Check(FabSync.Failures(failed) is null, "no failure report: the lines are used instead");
    File.WriteAllText(failed, """[{"title":"Old Barn","slug":"Old_Barn_1","error":"HTTP 503"},{"slug":"Nameless_2","error":"gone"}]""");
    Check(FabSync.Failures(failed) is [("Old Barn", "HTTP 503"), ("Nameless_2", "gone")], "the failure report is read");
    File.WriteAllText(failed, "[]");
    Check(FabSync.Failures(failed) is { Count: 0 }, "an empty report means nothing failed");

    File.WriteAllText(plan, """
        {"new":[{"title":"Stone Walls","slug":"Stone_Walls_1"},{"title":"Old Barn","slug":"Old_Barn_1"}],
         "updated":[{"title":"Fences","slug":"Fences_1","had":"1","build":"2"}],"same":[{"title":"Kept","slug":"Kept_1"}],"newer_engine":[]}
        """);
    var day = new DateTime(2026, 1, 2, 3, 4, 5);
    File.SetLastWriteTime(plan, day);
    Check(FabSync.PlanFolders(plan).SequenceEqual(["Stone_Walls_1", "Old_Barn_1", "Fences_1"]), "a plan's pack folders, new then updated");
    string twins = Path.Combine(scratch, "twins.json");
    File.WriteAllText(twins, """{"new":[{"title":"Rocks","slug":"Rocks_1"},{"title":"Rocks","slug":"Rocks_2"}],"updated":[],"same":[],"newer_engine":[]}""");
    Check(FabSync.PlanFolders(twins).SequenceEqual(["Rocks_1", "Rocks_2"]), "two packs with one title stay two folders");
    Check(FabSync.TrimPlan(plan, []) == 3 && File.Exists(plan), "nothing arrived: the plan stays whole");
    Check(FabSync.TrimPlan(plan, ["Stone_Walls_1", "Fences_1"]) == 1, "one pack is still missing");
    using (var d = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(plan)))
    {
        var r = d.RootElement;
        Check(r.GetProperty("new").GetArrayLength() == 1 && r.GetProperty("new")[0].GetProperty("slug").GetString() == "Old_Barn_1" && r.GetProperty("updated").GetArrayLength() == 0
            && r.GetProperty("same").GetArrayLength() == 3 && r.GetProperty("newer_engine").GetArrayLength() == 0, "the plan keeps what is missing and counts the rest as up to date");
    }

    Check(File.GetLastWriteTime(plan) == day, "the plan keeps the day of the comparison");
    Check(FabSync.TrimPlan(plan, ["Old_Barn_1"]) == 0 && !File.Exists(plan), "everything arrived: the plan goes");
    Check(FabSync.TrimPlan(plan, []) == -1, "no plan: nothing to do");
}

// ---- a download that is cut off: the packs that are in place wait to be indexed ----
void CutOff()
{
    string packs = Path.Combine(scratch, "cut", "packs"), work = Path.Combine(scratch, "cut", "work"), waiting = FabSync.ToIndex(work);
    Directory.CreateDirectory(work);
    Check(FabSync.Arrived(work, packs).Length == 0 && !File.Exists(waiting), "no download was going: nothing arrived");

    Record("Fences_1", "1");  // an updated pack, as it is before the download
    Record("Kept_1", "7");
    File.WriteAllLines(waiting, ["Earlier_1"]);  // left by a run before
    FabSync.Mark(work, packs, "pack.json", ["Stone_Walls_1", "Fences_1", "Kept_1", "Old_Barn_1"]);
    // the tool: one pack whole, the next one in place with no line after it yet (it is fetching the store page), then the stop
    var said = new DownloadLines();
    said.Add("12:00:02 DOWNLOAD Stone Walls");
    Record("Stone_Walls_1", "3");
    said.Add("12:00:09 DOWNLOAD Fences");
    Record("Fences_1", "2");
    Check(said.Finished.SequenceEqual(["Stone Walls"]), "the tool's lines do not tell that the pack going at the stop is in place");
    Check(FabSync.Arrived(work, packs).SequenceEqual(["Stone_Walls_1", "Fences_1"]), "the packs' records do: a new one that is there, an updated one that was written again; not one left as it was or still missing");
    Check(File.ReadAllLines(waiting).SequenceEqual(["Earlier_1", "Stone_Walls_1", "Fences_1"]), "they wait to be indexed, after what waited before");
    Check(FabSync.Arrived(work, packs).Length == 0 && File.ReadAllLines(waiting).Length == 3, "told once");

    // the app closed during the download: nothing ran after the tool, and the next start makes up for it
    FabSync.Mark(work, packs, "pack.json", ["Fences_1", "Old_Barn_1"]);
    Record("Fences_1", "3");
    Check(Directory.GetFiles(work).Length == 2, "what a download started from is kept in the work folder, not in the app");
    Check(FabSync.Arrived(work, packs).SequenceEqual(["Fences_1"]) && File.ReadAllLines(waiting).Length == 3, "found at the next start; a pack that waits already is not listed twice");

    File.WriteAllText(Path.Combine(work, "downloading.json"), "{broken");
    Check(FabSync.Arrived(work, packs).Length == 0, "a broken file there stops nothing");
    FabSync.Mark(work, packs, "pack.json", ["Old_Barn_1"]);
    Record("Old_Barn_1", "1");
    Check(FabSync.Arrived(work, packs).SequenceEqual(["Old_Barn_1"]), "and the next download starts from its own state");

    void Record(string pack, string build)
    {
        Directory.CreateDirectory(Path.Combine(packs, pack));
        File.WriteAllText(Path.Combine(packs, pack, "pack.json"), $$"""{"title": "made up", "build": "{{build}}"}""");
    }
}

// ---- LibraryLock against tools/library_lock.py ----
void Locks()
{
    string packs = Path.Combine(scratch, "packs"), file = Path.Combine(packs, LibraryLock.Name), host = System.Net.Dns.GetHostName();
    Directory.CreateDirectory(packs);
    Check(Throws<IOException>(() => LibraryLock.Take(Path.Combine(scratch, "not-there"), "x")), "a missing packs folder is an error, not a lock");
    // where a process's start can be read (Linux, Windows), a lock says when its holder started
    bool starts = Py("print(L._start(L.os.getpid()) is not None)").Out == "True";
    if (!starts)
    {
        Console.WriteLine("a process's start cannot be read here: telling a holder from a later process with its pid is not checked");
    }

    // the app holds: Python reads the same file, refuses, and passes as a tool the app started
    using (LibraryLock.Take(packs, "app job"))
    {
        Check(LibraryLock.HolderOf(packs) is { What: "app job" } h && h.Pid == Environment.ProcessId && h.Host == host, "the app's lock names it");
        Check(Py("h = L.holder(d); print(h['what'], h['pid'], h['host'] == __import__('socket').gethostname())").Out == $"app job {Environment.ProcessId} True", "Python reads the app's lock");
        Check(Environment.GetEnvironmentVariable(LibraryLock.Env) == $"{Environment.ProcessId}", "the holder's pid is handed down");
        Check(Py(Hold).Code == 0 && File.Exists(file), "a tool started by the app passes and leaves the app's lock");
        var (code, said) = Py(Hold, asChild: false);
        Check(code == 3 && said.Contains("in use: app job on", StringComparison.Ordinal), "a tool started by someone else is refused: " + said);
        if (starts)
        {
            Check(Py("h = L._record(L._text(L.os.path.join(d, L.NAME))); print(h['start'] == L._start(h['pid']))").Out == "True", "Python reads the app's start as the app wrote it");
            Check(!said.Contains("delete", StringComparison.Ordinal), "a holder that is surely there: nobody is told to delete its lock");
        }
        using (LibraryLock.Take(packs, "inside"))
        {
        }

        Check(LibraryLock.HolderOf(packs) is { What: "app job" }, "a job inside the job does not let go of the lock");
    }

    Check(!File.Exists(file) && Environment.GetEnvironmentVariable(LibraryLock.Env) is null, "let go: no file, no pid handed down");

    // Python holds: the app is refused, passes as its child, and takes the library when the tool is done
    using (Process tool = Start(Hold))
    {
        Check(tool.StandardOutput.ReadLine() == "held", "the Python tool holds the library");
        LibraryLock.Holder? who = Busy(packs)?.Holder;
        Check(who is { What: "tool" } && who.Pid == tool.Id && who.ToString().StartsWith($"tool on {host} since ", StringComparison.Ordinal), "the app is refused and knows who holds it");
        Check(!starts || who is { Start: not null, Unsure: null }, "the app reads the tool's start as the tool wrote it: " + who);
        Environment.SetEnvironmentVariable(LibraryLock.Env, $"{tool.Id}");
        LibraryLock.Take(packs, "started by the tool").Dispose();
        Environment.SetEnvironmentVariable(LibraryLock.Env, null);
        Check(LibraryLock.HolderOf(packs) is { What: "tool" }, "the app as the holder's child passes and leaves the lock");
        tool.StandardInput.Close();
        tool.WaitForExit();
    }

    Check(!File.Exists(file), "the tool let go");

    // a lock nobody holds any more is taken over, one whose holder is alive never, with the rules of the Python tool:
    // here the process says it, however old the lock is; on another computer the holder's renewals do (the file's
    // time, set back here by "renewed" seconds)
    double now = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds, day = 24 * 3600, stale = LibraryLock.Stale.TotalSeconds;
    // a process that is there and is not the holder of anything: after a restart of the computer, or once the pids
    // have come round, a leftover lock's pid belongs to one like it
    using Process other = Start("print(L._start(L.os.getpid()) or '', flush=True)\nsys.stdin.read()");
    string began = other.StandardOutput.ReadLine() ?? "";
    var rows = new List<(string What, string Json, double Renewed, bool Free)>
    {
        ("a holder that is gone", Json(host, (1 << 22) + 12345, now), 0, true),
        ("another computer, not renewed for too long", Json("elsewhere", 1, now - stale - 60), stale + 60, true),
        ("a broken file", "{broken", 0, true),
        ("a lock with no pid", """{"host":"elsewhere","since":1}""", 0, true),
        ("our own pid from an earlier run", Json(host, Environment.ProcessId, now - 60), 60, true),
        ("another computer, taken a day ago and renewed a minute ago", Json("elsewhere", 1, now - day), 60, false),
        ("another computer, taken a minute ago", Json("elsewhere", 1, now - 60), day, false),
        ("a live process here", Json(host, 1, now), 0, false),
        ("a live process here, at work for longer than a day", Json(host, 1, now - day - 3600), day + 3600, false),
    };
    if (starts)
    {
        rows.Add(("a process here that started when the lock says, at work for days", Json(host, other.Id, now - 3 * day, began), 3 * day, false));
        rows.Add(("a process here with the holder's pid that started at another moment", Json(host, other.Id, now - 3 * day, began + "0"), 3 * day, true));
    }

    foreach (var (what, json, renewed, free) in rows)
    {
        File.WriteAllText(file, json);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(-renewed));
        bool python = Py("print(L.holder(d) is None)").Out == "True";
        if (what.StartsWith("our own", StringComparison.Ordinal))
        {
            Check(!python, "Python sees the app's pid as a live holder");
        }
        else
        {
            Check(python == free, $"Python: {what}");
        }

        if (free)
        {
            LibraryLock.Take(packs, "after").Dispose();
            Check(!File.Exists(file), $"taken over and let go: {what}");
        }
        else
        {
            Check(Busy(packs) is not null && File.Exists(file), $"refused: {what}");
        }
    }

    // a lock that does not say when its holder started (an earlier version wrote it; a computer where that cannot be
    // read) is kept by any process with its pid: both sides then name the file and say when to delete it
    File.WriteAllText(file, Json(host, other.Id, now - 3 * day));
    LibraryBusyException? kept = Busy(packs);
    Check(kept is { Holder.Unsure: not null } && kept.Message.Contains("delete " + file, StringComparison.Ordinal) && kept.Message.Contains(" since ", StringComparison.Ordinal),
        "the app says how to get rid of a lock whose holder it cannot be sure of: " + kept?.Message);
    var (refused, why) = Py(Hold, asChild: false);
    Check(refused == 3 && why.Contains("delete " + file, StringComparison.Ordinal), "Python says the same: " + why);
    if (starts)
    {
        File.WriteAllText(file, Json(host, other.Id, now, began));
        Check(Busy(packs) is { Holder: { Unsure: null } sure } && !sure.ToString().Contains("delete", StringComparison.Ordinal), "the app does not say it of a holder that is surely there");
    }

    // a lock file that is there and cannot be read (a share that fails) is not a leftover: its holder may be alive
    if (!OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess)
    {
        File.SetUnixFileMode(file, UnixFileMode.None);
        LibraryBusyException? unread = Busy(packs);
        (refused, why) = Py(Hold, asChild: false);
        bool thrown = Throws<LibraryBusyException>(() => LibraryLock.HolderOf(packs));
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Check(unread is { Holder: null } && unread.Message.Contains("could not be read", StringComparison.Ordinal) && thrown, "the app takes nothing from a lock it cannot read: " + unread?.Message);
        Check(refused == 3 && why.Contains("could not be read", StringComparison.Ordinal), "nor does Python: " + why);
        Check(File.ReadAllText(file).Contains($"\"pid\": {other.Id}", StringComparison.Ordinal), "the lock that could not be read is still there");
    }
    else
    {
        Console.WriteLine("a lock file that cannot be read is not checked here");
    }

    other.StandardInput.Close();
    other.WaitForExit();
    File.Delete(file);

    // one run at a time takes a leftover over: while another one is at it (its guard is there), busy, and the
    // leftover stays; a guard left by a run that died at it does not stand for good
    string guard = file + ".take", leftover = Json(host, (1 << 22) + 12345, now);
    File.WriteAllText(file, leftover);
    File.WriteAllText(guard, "");
    Check(Busy(packs) is { Message: var taking } && taking.Contains("being taken", StringComparison.Ordinal) && File.ReadAllText(file) == leftover && File.Exists(guard),
        "the app leaves a leftover that another run is taking over");
    (refused, why) = Py(Hold, asChild: false);
    Check(refused == 3 && why.Contains("being taken", StringComparison.Ordinal) && File.ReadAllText(file) == leftover, "so does Python: " + why);
    File.SetLastWriteTimeUtc(guard, DateTime.UtcNow - LibraryLock.Guard - TimeSpan.FromSeconds(5));
    using (LibraryLock.Take(packs, "after a dead take-over"))
    {
        Check(LibraryLock.HolderOf(packs) is { What: "after a dead take-over" } && !File.Exists(guard), "a guard left by a run that died is taken away with the leftover");
    }

    File.WriteAllText(guard, "");
    LibraryLock.Take(packs, "a free library").Dispose();  // the guard is for leftovers only
    File.Delete(guard);
    Check(!File.Exists(file), "a free library is taken without asking about a take-over");

    // the holder renews its lock while it works: the app, and a Python tool as the app reads it
    bool Renewed()
    {
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        for (int i = 0; i < 100 && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(1); i++)
        {
            Thread.Sleep(50);
        }

        return DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromMinutes(1);
    }

    using (LibraryLock.Take(packs, "a long job", TimeSpan.FromMilliseconds(50)))
    {
        Check(Renewed() && Renewed(), "the app renews its lock while it holds the library");
        Check(Py("print(L.holder(d)['what'])", asChild: false).Out == "a long job", "Python reads the renewed lock");
    }

    using (Process tool = Start("L.RENEW = 0.05\n" + Hold))
    {
        Check(tool.StandardOutput.ReadLine() == "held", "the Python tool holds the library");
        Check(Renewed() && Renewed(), "the Python tool renews its lock while it holds the library");
        tool.StandardInput.Close();
        tool.WaitForExit();
    }

    Check(!File.Exists(file), "the tool let go after renewing");

    // letting go only ever takes one's own lock away: another run that saw the holder as gone holds the library now
    using (Process tool = Start(Hold))
    {
        Check(tool.StandardOutput.ReadLine() == "held", "the Python tool holds the library");
        File.WriteAllText(file, Json("elsewhere", 1, now));
        tool.StandardInput.Close();
        tool.WaitForExit();
        Check(tool.ExitCode == 0 && File.Exists(file) && Busy(packs) is { Holder.Host: "elsewhere" }, "a Python tool that ends leaves another holder's lock");
    }

    File.Delete(file);
    IDisposable mine = LibraryLock.Take(packs, "a job", TimeSpan.FromMilliseconds(50));
    File.WriteAllText(file, Json("elsewhere", 1, now));
    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-30));
    Thread.Sleep(500);
    Check(DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(20), "the app does not renew another holder's lock");
    mine.Dispose();
    Check(File.Exists(file) && Busy(packs) is { Holder.Host: "elsewhere" }, "the app leaves another holder's lock when it lets go");
    File.Delete(file);

    // taking a leftover over: two runs see the same one, and the second must not take away the lock the first has put
    // there since. The lock is a pipe here, so that each read gets what this check hands out next: the leftover when
    // it is judged, the first run's lock from then on.
    [DllImport("libc", SetLastError = true)]
    static extern int mkfifo(string path, uint mode);
    if (!OperatingSystem.IsWindows() && mkfifo(file, 0x180) == 0)  // rw for the owner
    {
        string[] reads = [Json(host, (1 << 22) + 12345, now), Json("elsewhere", 1, now), Json("elsewhere", 1, now)];
        var hands = new Thread(() =>
        {
            foreach (string text in reads)
            {
                File.WriteAllText(file, text);  // waits until the lock is read
                Thread.Sleep(300);              // the reader has closed it by then: the next text is a read of its own
            }
        }) { IsBackground = true };
        hands.Start();
        Task<LibraryBusyException?> second = Task.Run(() => Busy(packs));
        Check(second.Wait(TimeSpan.FromSeconds(20)) && second.Result is { Holder.Host: "elsewhere" } && File.Exists(file),
            "a lock put in a leftover's place meanwhile is not taken away");
        File.Delete(file);
    }
    else
    {
        Console.WriteLine("no named pipes here: taking over a leftover that changes meanwhile is not checked");
    }
}

// ---- Stop: the tool and what it started are gone ----
async Task Stop()
{
    string script = Path.Combine(scratch, "sleeper.py");
    // like the indexer: a helper in a session of its own; with "orphan" also one that left the tool's process tree
    File.WriteAllText(script, """
        import os, subprocess, sys, time
        nap = [sys.executable, '-c', 'import time; time.sleep(600)']
        pids = [os.getpid(), subprocess.Popen(nap, start_new_session=True).pid]
        if 'orphan' in sys.argv:
            between = "import subprocess, sys; print(subprocess.Popen(%r, start_new_session=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).pid)" % (nap,)
            pids.append(int(subprocess.run([sys.executable, '-c', between], capture_output=True, text=True, check=True).stdout))
        print('HOLDER', os.environ.get('SHELF_LOCK_PID'), flush=True)
        print('PIDS', *pids, flush=True)
        time.sleep(600)
        """);

    using var never = new CancellationTokenSource();
    never.Cancel();
    Check(await FabSync.RunAsync(settings, script, [], _ => { }, cancel: never.Token) == -1, "a stopped job starts no tool");

    // a job as the app runs one: the library held, the tool started inside
    using IDisposable held = LibraryLock.Take(Path.Combine(scratch, "packs"), "a job");
    // the real index tool on a library with no pack: its last line is the one the app reads
    var index = new IndexLines();
    int code = await FabSync.RunAsync(settings, "index_library.py", ["--packs", Path.Combine(scratch, "packs"), "--index", Path.Combine(scratch, "index")], index.Add);
    Check(code == 0 && index.Total == (0, 0), $"the index tool's own count is read from its last line ({index.Last})");

    using var stop = new CancellationTokenSource();
    var seen = new TaskCompletionSource<int[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var said = new List<string>();
    Task<int> run = FabSync.RunAsync(settings, script, scope ? ["orphan"] : [], l =>
    {
        lock (said)
        {
            said.Add(l);
        }

        if (l.StartsWith("PIDS ", StringComparison.Ordinal))
        {
            seen.TrySetResult([.. l.Split(' ').Skip(1).Select(p => int.Parse(p, CultureInfo.InvariantCulture))]);
        }
    }, cancel: stop.Token);
    if (await Task.WhenAny(seen.Task, run, Task.Delay(TimeSpan.FromSeconds(60))) != seen.Task)
    {
        stop.Cancel();
        throw new InvalidOperationException("FAIL the made-up tool did not start: " + string.Join(" | ", said));
    }

    int[] pids = await seen.Task;
    started.AddRange(pids);
    Check(pids.Length == (scope ? 3 : 2) && pids.All(Alive), "the tool and what it started are running");
    lock (said)
    {
        Check(said.Contains($"HOLDER {Environment.ProcessId}"), "a tool the app starts while it holds the library gets the holder's pid");
    }

    var watch = Stopwatch.StartNew();
    stop.Cancel();
    Check(await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30))) == run, "the run ends when it is stopped");
    await run;
    for (int i = 0; i < 100 && pids.Any(Alive); i++)
    {
        await Task.Delay(100);
    }

    Check(!pids.Any(Alive), "after a stop nothing of the tool is left; still there: " + string.Join(", ", pids.Where(Alive)));
    Check(watch.Elapsed < TimeSpan.FromSeconds(20), "a stop is quick");
}

// ---- helpers ----

// with the Python lock tool as L and the packs folder as d
(int Code, string Out) Py(string code, bool asChild = true)
{
    using Process p = Start(code, asChild);
    p.StandardInput.Close();
    string o = p.StandardOutput.ReadToEnd().Trim();
    p.WaitForExit();
    return (p.ExitCode, o);
}

Process Start(string code, bool asChild = true)
{
    var psi = new ProcessStartInfo(python)
    {
        ArgumentList = { "-I", "-B", "-c", "import sys\nsys.path.insert(0, sys.argv[1])\nd = sys.argv[2]\nimport library_lock as L\n" + code, tools, Path.Combine(scratch, "packs") },
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
    };
    if (!asChild)
    {
        psi.Environment.Remove(LibraryLock.Env);
    }

    Process p = Process.Start(psi)!;
    started.Add(p.Id);
    return p;
}

static string Json(string host, int pid, double since, string? start = null) =>
    $$"""{"host": "{{host}}", "pid": {{pid}}, "what": "made up", "since": {{since.ToString(CultureInfo.InvariantCulture)}}{{(start is null ? "" : $", \"start\": \"{start}\"")}}}""";

static LibraryBusyException? Busy(string packs)
{
    try
    {
        LibraryLock.Take(packs, "second").Dispose();
        return null;
    }
    catch (LibraryBusyException e)
    {
        return e;
    }
}

static bool Throws<T>(Action a)
    where T : Exception
{
    try
    {
        a();
        return false;
    }
    catch (T)
    {
        return true;
    }
}

static bool Alive(int pid)
{
    try
    {
        using Process p = Process.GetProcessById(pid);
        // killed but not collected yet by its new parent: gone for our purpose
        return !OperatingSystem.IsLinux() || !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ", StringComparison.Ordinal);
    }
    catch (Exception e) when (e is ArgumentException or IOException)
    {
        return false;
    }
}

static void Check(bool ok, string what)
{
    if (!ok)
    {
        throw new InvalidOperationException("FAIL " + what);
    }

    Console.WriteLine("ok " + what);
}
