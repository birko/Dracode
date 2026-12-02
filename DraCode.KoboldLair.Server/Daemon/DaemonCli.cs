using DraCode.KoboldLair.Discovery;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DraCode.KoboldLair.Server.Daemon;

/// <summary>
/// <c>--daemon</c>, <c>--stop</c> and <c>--status</c> (TASK-047): each runs, prints one line and exits, without starting a
/// server of its own. Exit codes follow the LSB init-script convention for status: 0 running, 1 a stale state file,
/// 3 not running.
/// </summary>
public static class DaemonCli
{
    /// <summary>How long <c>--daemon</c> waits for the daemon to write its state file.</summary>
    public static TimeSpan StartupWait { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>Added to the daemon's shutdown budget before <c>--stop</c> gives up waiting and kills it.</summary>
    public static readonly TimeSpan StopMargin = TimeSpan.FromSeconds(15);

    public static Task<int> RunAsync(DaemonVerb verb, string[] args, TextWriter output) => verb switch
    {
        DaemonVerb.Spawn => SpawnAsync(DaemonPaths.Resolve(), args, ContentRootOf(args), output),
        DaemonVerb.Stop => StopAsync(DaemonPaths.Resolve(), output, force: args.Contains("--force")),
        DaemonVerb.Status => StatusAsync(DaemonPaths.Resolve(), output),
        _ => throw new ArgumentOutOfRangeException(nameof(verb)),
    };

    /// <summary>The content root a foreground run with these arguments would have: <c>--contentRoot</c>, else the current folder.</summary>
    private static string ContentRootOf(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i].StartsWith("--contentRoot=", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(args[i]["--contentRoot=".Length..]);
            if (args[i].Equals("--contentRoot", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
                return Path.GetFullPath(args[i + 1]);
        }
        return Directory.GetCurrentDirectory();
    }

    public static async Task<int> SpawnAsync(DaemonPaths paths, IReadOnlyList<string> args, string contentRoot, TextWriter output)
    {
        var status = DaemonState.Inspect(paths);
        if (status.Kind == DaemonStatusKind.Running)
        {
            await output.WriteLineAsync($"KoboldLair daemon already running (pid {status.State!.Pid}).");
            return 1;
        }
        if (status.Kind == DaemonStatusKind.Stale)
            DaemonState.Remove(paths);

        paths.EnsureHome(); // its working directory
        int pid;
        try { pid = StartDetached(DaemonStartInfo(paths, args, contentRoot)); }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            await output.WriteLineAsync($"Could not start the KoboldLair daemon: {ex.Message}");
            return 1;
        }

        var deadline = DateTime.UtcNow + StartupWait;
        while (DateTime.UtcNow < deadline)
        {
            if (DaemonState.Read(paths) is { } state && state.Pid == pid)
            {
                await output.WriteLineAsync(
                    $"KoboldLair daemon started (pid {pid}) on {string.Join(", ", state.Addresses)}; log: {paths.LogFile}");
                return 0;
            }
            if (!IsRunning(pid))
            {
                // Another daemon may have won the lock between the check above and the start
                var winner = DaemonState.Inspect(paths);
                await output.WriteLineAsync(winner.Kind == DaemonStatusKind.Running
                    ? $"KoboldLair daemon already running (pid {winner.State!.Pid})."
                    : $"The KoboldLair daemon exited while starting; see {paths.LogFile}.");
                return 1;
            }
            await Task.Delay(250);
        }

        await output.WriteLineAsync($"The KoboldLair daemon (pid {pid}) did not report ready within {StartupWait.TotalSeconds:0} s; see {paths.LogFile}.");
        return 1;
    }

    /// <summary>
    /// Stops the daemon gracefully; with <paramref name="force"/> (<c>--stop --force</c>, the recovery for a daemon that
    /// does not answer) kills it at once. A stale state file is removed either way.
    /// </summary>
    public static async Task<int> StopAsync(DaemonPaths paths, TextWriter output, bool force = false)
    {
        var status = DaemonState.Inspect(paths);
        switch (status.Kind)
        {
            case DaemonStatusKind.NotRunning:
                await output.WriteLineAsync("KoboldLair daemon is not running.");
                return 0;
            case DaemonStatusKind.Stale:
                DaemonState.Remove(paths);
                await output.WriteLineAsync($"KoboldLair daemon is not running (removed a stale state file naming pid {status.State!.Pid}).");
                return 0;
        }

        var state = status.State!;
        using var process = Process.GetProcessById(state.Pid);
        if (force)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            DaemonState.Remove(paths);
            await output.WriteLineAsync($"KoboldLair daemon (pid {state.Pid}) killed (--force).");
            return 0;
        }
        if (!SignalStop(paths, state.Pid))
        {
            await output.WriteLineAsync($"Could not signal the KoboldLair daemon (pid {state.Pid}) to stop.");
            return 1;
        }

        var budget = TimeSpan.FromSeconds(Math.Max(1, state.ShutdownTimeoutSeconds)) + StopMargin;
        using var wait = new CancellationTokenSource(budget);
        try
        {
            await process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            DaemonState.Remove(paths);
            await output.WriteLineAsync($"KoboldLair daemon (pid {state.Pid}) did not stop within {budget.TotalSeconds:0} s and was killed.");
            return 1;
        }

        DaemonState.Remove(paths); // a graceful stop removed it already; a crash on the way out may not have
        await output.WriteLineAsync($"KoboldLair daemon (pid {state.Pid}) stopped.");
        return 0;
    }

    public static async Task<int> StatusAsync(DaemonPaths paths, TextWriter output)
    {
        var status = DaemonState.Inspect(paths);
        switch (status.Kind)
        {
            case DaemonStatusKind.NotRunning:
                await output.WriteLineAsync("KoboldLair daemon is not running.");
                return 3;
            case DaemonStatusKind.Stale:
                await output.WriteLineAsync(
                    $"KoboldLair daemon is not running, but {paths.StateFile} names pid {status.State!.Pid}; --stop removes it.");
                return 1;
        }

        var state = status.State!;
        var health = await ProbeAsync(state);
        await output.WriteLineAsync(
            $"KoboldLair daemon running (pid {state.Pid}, since {state.StartedAt:u}) on {string.Join(", ", state.Addresses)}; GET / {health}.");
        return 0;
    }

    private static async Task<string> ProbeAsync(DaemonState state)
    {
        var address = state.Addresses.FirstOrDefault();
        if (address == null)
            return "not tried (no address recorded)";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(LocalDaemon.Reachable(address), "/"));
            if (state.Token != null)
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", state.Token);
            var response = await http.SendAsync(request);
            return response.IsSuccessStatusCode ? "answered" : $"answered {(int)response.StatusCode}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            return $"did not answer ({ex.Message})";
        }
    }

    /// <summary>
    /// How the detached daemon is started: this server with the same arguments, <c>--daemon</c> replaced by
    /// <see cref="DaemonCommandLine.RunFlag"/>, the spawner's content root (so it reads the same settings), and its home as
    /// the working directory.
    /// </summary>
    public static ProcessStartInfo DaemonStartInfo(DaemonPaths paths, IReadOnlyList<string> args, string contentRoot)
    {
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("The server's executable path is unknown.");
        var start = new ProcessStartInfo(processPath)
        {
            WorkingDirectory = paths.Home,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // Run through `dotnet DraCode.KoboldLair.Server.dll`: the host needs the assembly again
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(DaemonCli).Assembly.Location);

        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--daemon") continue;
            if (args[i].Equals("--contentRoot", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
            if (args[i].StartsWith("--contentRoot=", StringComparison.OrdinalIgnoreCase)) continue;
            start.ArgumentList.Add(args[i]);
        }
        start.ArgumentList.Add(DaemonCommandLine.RunFlag);
        start.ArgumentList.Add("--contentRoot");
        start.ArgumentList.Add(contentRoot);
        return start;
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    // ---- Stopping: SIGTERM on Unix (the host stops gracefully on it), the daemon's named event on Windows ----

    private static bool SignalStop(DaemonPaths paths, int pid)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!EventWaitHandle.TryOpenExisting(paths.StopEventName, out var stop))
                return false;
            using (stop) return stop.Set();
        }
        return SysKill(pid, 15) == 0;
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SysKill(int pid, int signal);

    // ---- Starting detached ----

    /// <summary>
    /// Starts the daemon with no console and none of this process's handles, so it outlives the terminal and a caller
    /// reading this process's output is not kept waiting on it. Windows: CreateProcess with DETACHED_PROCESS, a new
    /// process group and no inherited handles (and out of the caller's job when that is allowed). Unix: a new session
    /// (setsid) with its standard streams on /dev/null.
    /// </summary>
    private static int StartDetached(ProcessStartInfo start)
    {
        if (OperatingSystem.IsWindows())
            return StartDetachedWindows(start);

        var shell = new ProcessStartInfo(File.Exists("/usr/bin/setsid") ? "/usr/bin/setsid" : "/bin/sh")
        {
            WorkingDirectory = start.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (shell.FileName == "/usr/bin/setsid") shell.ArgumentList.Add("/bin/sh");
        shell.ArgumentList.Add("-c");
        shell.ArgumentList.Add("exec \"$0\" \"$@\" </dev/null >/dev/null 2>&1 & echo $!");
        shell.ArgumentList.Add(start.FileName);
        foreach (var a in start.ArgumentList) shell.ArgumentList.Add(a);

        using var launcher = Process.Start(shell)!;
        var pidLine = launcher.StandardOutput.ReadLine();
        launcher.WaitForExit();
        return int.TryParse(pidLine, out var pid) ? pid : throw new IOException("The daemon's launcher reported no pid.");
    }

    private const uint DetachedProcess = 0x00000008;
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateBreakawayFromJob = 0x01000000;

    private static int StartDetachedWindows(ProcessStartInfo start)
    {
        var commandLine = new StringBuilder(Quote(start.FileName));
        foreach (var a in start.ArgumentList) commandLine.Append(' ').Append(Quote(a));

        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        foreach (var flags in new[] { DetachedProcess | CreateNewProcessGroup | CreateBreakawayFromJob, DetachedProcess | CreateNewProcessGroup })
        {
            // A job that forbids breaking away refuses the first; the second starts the daemon inside it
            if (CreateProcess(null, new StringBuilder(commandLine.ToString()), IntPtr.Zero, IntPtr.Zero, false, flags,
                    IntPtr.Zero, start.WorkingDirectory, ref startup, out var info))
            {
                CloseHandle(info.hThread);
                CloseHandle(info.hProcess);
                return info.dwProcessId;
            }
        }
        throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>Quotes one argument for a Windows command line (the rules CommandLineToArgvW reads).</summary>
    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0)
            return arg;
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') quoted.Append('\\', backslashes * 2 + 1).Append('"');
            else quoted.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateProcessW")]
    private static extern bool CreateProcess(string? applicationName, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
