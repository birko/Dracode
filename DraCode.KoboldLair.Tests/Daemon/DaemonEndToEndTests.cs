using System.Diagnostics;
using System.Text.Json;
using DraCode.KoboldLair.Server.Daemon;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Daemon;

/// <summary>
/// The real server, as a person would run it (TASK-047): <c>--daemon</c> returns once the daemon is up; <c>--status</c>
/// sees it; a second <c>--daemon</c> is refused by the lock; <c>--stop</c> drains it and removes its state and lock. The
/// daemon runs in the Testing environment on a free loopback port with a scratch home and projects folder.
/// </summary>
public class DaemonEndToEndTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kl-daemon-e2e", Guid.NewGuid().ToString("N"));
    private string Home => Path.Combine(_root, "home");
    private string Projects => Path.Combine(_root, "projects");

    /// <summary>The server project's folder, the content root a person running it from there would have.</summary>
    private static readonly string ServerFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "DraCode.KoboldLair.Server"));

    public void Dispose()
    {
        // Never leave a daemon behind, whatever the test did
        var state = DaemonState.Read(DaemonPaths.At(Home));
        if (state != null)
            try { Process.GetProcessById(state.Pid).Kill(entireProcessTree: true); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private async Task<(int Code, string Output)> ServerAsync(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows()
            ? "DraCode.KoboldLair.Server.exe" : "DraCode.KoboldLair.Server"))
        {
            WorkingDirectory = ServerFolder,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment["KOBOLDLAIR_HOME"] = Home;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
        start.Environment["KoboldLair__ProjectsPath"] = Projects;
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";

        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await stdout + await stderr);
    }

    [Fact]
    public async Task Daemon_starts_detached_reports_status_refuses_a_second_and_stops_cleanly()
    {
        var paths = DaemonPaths.At(Home);

        var started = await ServerAsync("--daemon");
        started.Code.Should().Be(0, started.Output);
        var state = DaemonState.Read(paths)!;
        state.Should().NotBeNull();
        var daemon = Process.GetProcessById(state.Pid);
        daemon.HasExited.Should().BeFalse("--daemon returned, the daemon runs on");
        File.Exists(paths.LockFile).Should().BeTrue();
        state.Addresses.Should().NotBeEmpty();

        var status = await ServerAsync("--status");
        status.Code.Should().Be(0, status.Output);
        status.Output.Should().Contain("running").And.Contain(state.Pid.ToString());

        var second = await ServerAsync("--daemon");
        second.Code.Should().NotBe(0, "one daemon per user");
        second.Output.Should().Contain("already running");
        DaemonState.Read(paths)!.Pid.Should().Be(state.Pid, "the refused one changes nothing");

        var stopped = await ServerAsync("--stop");
        stopped.Code.Should().Be(0, stopped.Output);
        daemon.WaitForExit(TimeSpan.FromSeconds(5)).Should().BeTrue();
        File.Exists(paths.StateFile).Should().BeFalse("a graceful stop removes the state");
        File.Exists(paths.LockFile).Should().BeFalse("and releases the lock");
        File.ReadAllText(paths.LogFile).Should().Contain("Application is shutting down", "it stopped gracefully, logged to its file");

        (await ServerAsync("--status")).Code.Should().Be(3);
    }
}
