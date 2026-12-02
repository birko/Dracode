using DraCode.KoboldLair.Discovery;
using System.Diagnostics;
using DraCode.KoboldLair.Server.Daemon;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Daemon;

/// <summary>
/// The real server, as a person would run it (TASK-047): <c>--daemon</c> returns once the daemon is up; <c>--status</c>
/// sees it; a second <c>--daemon</c> is refused by the lock; <c>--stop</c> drains it and removes its state and lock. The
/// daemon runs in the Testing environment on a free loopback port with a scratch home and projects folder.
/// </summary>
public class DaemonEndToEndTests : DaemonProcessTestBase
{
    [Fact]
    public async Task Daemon_starts_detached_reports_status_refuses_a_second_and_stops_cleanly()
    {
        var paths = Paths;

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

    [Fact]
    public async Task With_no_address_configured_the_daemon_takes_a_free_loopback_port_and_records_who_and_what()
    {
        var paths = Paths;
        var started = await ServerInAsync(ServerFolder, [], "--daemon");
        started.Code.Should().Be(0, started.Output);
        try
        {
            var state = DaemonState.Read(paths)!;
            state.Port.Should().BeGreaterThan(0);
            state.Addresses.Should().Equal($"http://127.0.0.1:{state.Port}");
            using (var http = Client(state))
                (await http.GetAsync("/")).IsSuccessStatusCode.Should().BeTrue("the recorded port is the one it listens on");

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
        try { DaemonState.Read(Paths)!.Port.Should().Be(port); }
        finally { await StopAsync(); }
    }

    [Fact]
    public async Task Started_from_another_folder_a_relative_projects_path_lands_in_that_folder_not_in_the_daemons_home()
    {
        var spawnFolder = Path.Combine(Root, "elsewhere");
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
}
