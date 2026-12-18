using System.Diagnostics;
using System.Text;

namespace AssetShelf;

/// <summary>How the app starts its helpers on each system. On Linux with systemd, under a memory cap (systemd-run);
/// elsewhere, directly. Blender and Python are found on the PATH, or set in settings.json.</summary>
public static class Run
{
    private static readonly bool Systemd = OperatingSystem.IsLinux() && OnPath("systemd-run");

    /// <summary>systemd 253 and later take OOMPolicy= for a scope; an older systemd-run refuses the whole command.</summary>
    private static readonly Lazy<bool> OomPolicy = new(() => SystemdVersion() >= 253);

    /// <summary>How long a headless Blender job (turntable, Unity materials, mesh prep, .glb) may take before it is
    /// stopped. Generous: a large model read from a network share takes minutes, a hung Blender takes for ever.</summary>
    public static readonly TimeSpan BlenderTimeout = TimeSpan.FromMinutes(30);

    /// <summary>A process for <paramref name="cmd"/>, capped at <paramref name="memory"/> where the system can.
    /// <paramref name="detached"/>: it outlives the app (a Blender window).</summary>
    public static ProcessStartInfo Capped(string memory, bool detached, params string[] cmd)
    {
        var psi = new ProcessStartInfo(Systemd ? "systemd-run" : cmd[0]);
        if (Systemd)
        {
            foreach (string a in detached
                ? new[] { "--user", "--collect", "-q", "--setenv=DISPLAY", "--setenv=WAYLAND_DISPLAY", "--setenv=XDG_RUNTIME_DIR" }
                : new[] { "--user", "--scope", "-q" })
            {
                psi.ArgumentList.Add(a);
            }

            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add($"MemoryMax={memory}");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add("MemorySwapMax=0");
            if (OomPolicy.Value)
            {
                // systemd's default (stop) ends every process of the unit when one of them is killed for memory: the
                // indexer went down with the Blender it had started, before it could note the file and carry on, and
                // the next run stalled on the same pack. With continue only the process that outgrew the cap goes.
                psi.ArgumentList.Add("-p");
                psi.ArgumentList.Add("OOMPolicy=continue");
            }

            psi.ArgumentList.Add(cmd[0]);
        }

        foreach (string a in cmd.Skip(1))
        {
            psi.ArgumentList.Add(a);
        }

        return psi;
    }

    /// <summary>Runs <paramref name="psi"/> to its end and returns its exit code and the last part of what it printed.
    /// Both pipes are read at once: read one after the other, a child that fills the second (64 KB) while we wait
    /// on the first never ends. After <paramref name="timeout"/> it is stopped with everything it started, and an
    /// <see cref="InvalidOperationException"/> naming <paramref name="what"/> is thrown (what the callers of a failed
    /// job already show in the status bar).</summary>
    public static async Task<(int Exit, string Out, string Err)> ToEndAsync(ProcessStartInfo psi, TimeSpan timeout, string what)
    {
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        using Process p = Process.Start(psi) ?? throw new InvalidOperationException($"{what}: {psi.FileName} did not start");
        Task<string> output = TailAsync(p.StandardOutput), errors = TailAsync(p.StandardError);
        // the limit covers the pipes as well as the exit: something the tool left running can hold a pipe open
        Task ended = Task.WhenAll(p.WaitForExitAsync(), output, errors);
        using var limit = new CancellationTokenSource();
        if (await Task.WhenAny(ended, Task.Delay(timeout, limit.Token)).ConfigureAwait(false) != ended)
        {
            Stop(p);
            // the pipes close once the whole tree is gone; if something got away with one, do not wait on it
            await Task.WhenAny(ended, Task.Delay(5000)).ConfigureAwait(false);
            _ = ended.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);  // a read cut off by the stop is no news
            Log.Write("run", $"{what}: stopped, no end after {Minutes(timeout)}");
            throw new InvalidOperationException($"{what}: stopped, it had not finished after {Minutes(timeout)}");
        }

        limit.Cancel();
        await ended.ConfigureAwait(false);
        return (p.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false));
    }

    /// <summary>For a job that reads its own pipes: stops <paramref name="p"/> and everything it started once
    /// <paramref name="after"/> has passed, unless the returned watch is disposed first (the job ended).</summary>
    public static IDisposable KillAfter(Process p, TimeSpan after, string what) => new Timer(_ =>
    {
        Log.Write("run", $"{what}: stopped, no end after {Minutes(after)}");
        Stop(p);
    }, null, after, Timeout.InfiniteTimeSpan);

    private static string Minutes(TimeSpan t) => t.TotalMinutes >= 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalSeconds:0} s";

    private static void Stop(Process p)
    {
        try
        {
            p.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException)
        {
            // it ended by itself in the meantime (or part of its tree did)
        }
    }

    /// <summary>The last <paramref name="keep"/> characters a pipe carried: enough for the error at the end, and a
    /// job that prints for an hour does not pile up in memory.</summary>
    private static async Task<string> TailAsync(StreamReader pipe, int keep = 16_000)
    {
        var tail = new StringBuilder();
        char[] block = new char[4096];
        int n;
        while ((n = await pipe.ReadAsync(block).ConfigureAwait(false)) > 0)
        {
            tail.Append(block, 0, n);
            if (tail.Length > keep * 2)
            {
                tail.Remove(0, tail.Length - keep);
            }
        }

        return tail.Length > keep ? tail.ToString(tail.Length - keep, keep) : tail.ToString();
    }

    /// <summary>The Python that runs the tools: tools/.venv (a checkout) or <see cref="SyncVenv"/> when either exists,
    /// else python3 (python on Windows).</summary>
    public static string Python(Settings s) =>
        new[] { VenvPython(Path.Combine(s.Tools, ".venv")), VenvPython(SyncVenv) }.FirstOrDefault(File.Exists) ?? BasePython;

    /// <summary>The Python shipped in a release (python/ beside the app), else the system's; also makes <see cref="SyncVenv"/>.</summary>
    public static string BasePython => Path.Combine(AppContext.BaseDirectory, "python", OperatingSystem.IsWindows() ? "python.exe" : Path.Combine("bin", "python3")) is var b && File.Exists(b)
        ? b : OperatingSystem.IsWindows() ? "python" : "python3";

    /// <summary>Where the app sets up the sync tools' Python packages: under the user's data folder, since a release's
    /// tools/ may be read-only (an AppImage).</summary>
    public static string SyncVenv => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "asset-shelf", "venv");

    public static string VenvPython(string venv) =>
        OperatingSystem.IsWindows() ? Path.Combine(venv, "Scripts", "python.exe") : Path.Combine(venv, "bin", "python");

    /// <summary>ShelfIndex: published beside the tools in a release, or the build output in the repo; null when not built.</summary>
    public static string? ShelfIndex(Settings s)
    {
        string exe = OperatingSystem.IsWindows() ? "ShelfIndex.exe" : "ShelfIndex";
        return new[] { Path.Combine(s.Tools, "ShelfIndex", exe), Path.Combine(s.Tools, "ShelfIndex", "bin", "Release", "net10.0", exe) }.FirstOrDefault(File.Exists);
    }

    public static string Blender(Settings s) => s.Blender.Length > 0 ? s.Blender : "blender";

    /// <summary>The number in the first line of "systemd-run --version" ("systemd 255 (255.4-1)"); 0 when not known.</summary>
    private static int SystemdVersion()
    {
        if (!Systemd)
        {
            return 0;
        }

        try
        {
            using Process p = Process.Start(new ProcessStartInfo("systemd-run", "--version") { RedirectStandardOutput = true })!;
            string first = p.StandardOutput.ReadLine() ?? "";
            if (!p.WaitForExit(5000))
            {
                Stop(p);
            }

            string[] words = first.Split(' ');
            return words.Length > 1 && words[0] == "systemd" && int.TryParse(words[1].Split('.', '~', '-')[0], out int v) ? v : 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return 0;
        }
    }

    private static bool OnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(d => d.Length > 0 && File.Exists(Path.Combine(d, exe)));
}
