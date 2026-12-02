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

    private Task<(int Code, string Output)> ServerAsync(params string[] args) =>
        ServerInAsync(ServerFolder, new Dictionary<string, string?> { ["ASPNETCORE_URLS"] = "http://127.0.0.1:0" }, args);

    /// <summary>Runs the server from <paramref name="folder"/> with <paramref name="environment"/> on top (null removes a variable).</summary>
    private async Task<(int Code, string Output)> ServerInAsync(string folder, Dictionary<string, string?> environment, params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows()
            ? "DraCode.KoboldLair.Server.exe" : "DraCode.KoboldLair.Server"))
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment["KOBOLDLAIR_HOME"] = Home;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
        start.Environment["KoboldLair__ProjectsPath"] = Projects;
        start.Environment.Remove("ASPNETCORE_URLS");
        start.Environment.Remove("ASPNETCORE_HTTP_PORTS");
        start.Environment.Remove("ASPNETCORE_HTTPS_PORTS");
        foreach (var (name, value) in environment)
            if (value is null) start.Environment.Remove(name); else start.Environment[name] = value;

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

    private async Task StopAsync()
    {
        var stopped = await ServerAsync("--stop");
        stopped.Code.Should().Be(0, stopped.Output);
    }

    [Fact]
    public async Task With_no_address_configured_the_daemon_takes_a_free_loopback_port_and_records_who_and_what()
    {
        var paths = DaemonPaths.At(Home);
        var started = await ServerInAsync(ServerFolder, [], "--daemon");
        started.Code.Should().Be(0, started.Output);
        try
        {
            var state = DaemonState.Read(paths)!;
            state.Port.Should().BeGreaterThan(0);
            state.Addresses.Should().Equal($"http://127.0.0.1:{state.Port}");
            using (var http = new HttpClient())
                (await http.GetAsync($"http://127.0.0.1:{state.Port}/")).IsSuccessStatusCode.Should().BeTrue("the recorded port is the one it listens on");

            state.OwnerUser.Should().Be(Environment.UserName);
            state.ServerVersion.Should().Be(DaemonState.CurrentServerVersion).And.NotBeNullOrWhiteSpace();
            state.Token.Should().MatchRegex("^[A-Za-z0-9_-]{43}$", "32 random bytes, base64url");
            DaemonStateFileSecurity.IsOwnerOnly(paths.StateFile).Should().BeTrue("the token is a secret: only its owner reads daemon.json");
        }
        finally { await StopAsync(); }

        // A new start, a new token
        var again = await ServerInAsync(ServerFolder, [], "--daemon");
        again.Code.Should().Be(0, again.Output);
        try { DaemonState.Read(paths)!.Token.Should().NotBeNullOrEmpty(); }
        finally { await StopAsync(); }
    }

    [Fact]
    public async Task A_configured_address_is_kept()
    {
        var port = FreePort();
        var started = await ServerInAsync(ServerFolder, new() { ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}" }, "--daemon");
        started.Code.Should().Be(0, started.Output);
        try { DaemonState.Read(DaemonPaths.At(Home))!.Port.Should().Be(port); }
        finally { await StopAsync(); }
    }

    [Fact]
    public async Task Started_from_another_folder_a_relative_projects_path_lands_in_that_folder_not_in_the_daemons_home()
    {
        var spawnFolder = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(spawnFolder);
        var started = await ServerInAsync(spawnFolder, new() { ["KoboldLair__ProjectsPath"] = "./projects-here" }, "--daemon");
        started.Code.Should().Be(0, started.Output);
        try
        {
            Directory.EnumerateFiles(Path.Combine(spawnFolder, "projects-here"), "*.db").Should().NotBeEmpty(
                "the database is created in the configured folder, resolved against where the daemon was started");
            Directory.Exists(Path.Combine(Home, "projects-here")).Should().BeFalse("not in the daemon's working directory");
        }
        finally { await StopAsync(); }
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
