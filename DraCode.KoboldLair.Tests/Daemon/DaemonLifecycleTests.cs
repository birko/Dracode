using DraCode.KoboldLair.Discovery;
using Microsoft.Extensions.Configuration;
using System.Diagnostics;
using DraCode.KoboldLair.Server.Daemon;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Daemon;

/// <summary>
/// Daemon mode's lifecycle (TASK-047): <c>--daemon</c> / <c>--status</c> / <c>--stop</c>, the per-user lock, the state
/// file and the arguments the detached daemon is started with.
/// </summary>
public class DaemonLifecycleTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "kl-daemon-tests", Guid.NewGuid().ToString("N"));

    private DaemonPaths Paths => DaemonPaths.At(_home);

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch { }
    }

    [Fact]
    public void Home_is_koboldlair_in_the_user_profile_unless_KOBOLDLAIR_HOME_says_otherwise()
    {
        DaemonPaths.Resolve(_ => null).Home.Should().Be(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".koboldlair"));
        DaemonPaths.Resolve(name => name == "KOBOLDLAIR_HOME" ? _home : null).Home.Should().Be(Path.GetFullPath(_home));

        Paths.StateFile.Should().Be(Path.Combine(_home, "daemon.json"));
        Paths.LockFile.Should().Be(Path.Combine(_home, "daemon.lock"));
        Paths.LogFile.Should().Be(Path.Combine(_home, "daemon.log"));
    }

    [Fact]
    public void The_lock_lets_one_daemon_hold_it_and_is_removed_on_release()
    {
        using (var first = DaemonLock.TryAcquire(Paths))
        {
            first.Should().NotBeNull();
            DaemonLock.TryAcquire(Paths).Should().BeNull("a second daemon for the same user is refused");
        }

        File.Exists(Paths.LockFile).Should().BeFalse();
        using var again = DaemonLock.TryAcquire(Paths);
        again.Should().NotBeNull("released, the lock can be taken again");
    }

    [Fact]
    public void Status_reads_running_not_running_or_stale_from_the_state_file()
    {
        DaemonState.Inspect(Paths).Kind.Should().Be(DaemonStatusKind.NotRunning);

        var self = Process.GetCurrentProcess();
        DaemonState.Write(Paths, new DaemonState { Pid = self.Id, StartedAt = DateTime.UtcNow });
        DaemonState.Inspect(Paths).Kind.Should().Be(DaemonStatusKind.Running);

        // The same pid, but a process that started after the daemon did: the pid was reused, the daemon is gone
        DaemonState.Write(Paths, new DaemonState { Pid = self.Id, StartedAt = self.StartTime.ToUniversalTime().AddMinutes(-1) });
        DaemonState.Inspect(Paths).Kind.Should().Be(DaemonStatusKind.Stale);

        DaemonState.Write(Paths, new DaemonState { Pid = DeadPid(), StartedAt = DateTime.UtcNow });
        DaemonState.Inspect(Paths).Kind.Should().Be(DaemonStatusKind.Stale);
    }

    [Fact]
    public async Task Stop_cleans_up_a_stale_state_file_and_reports_nothing_running()
    {
        DaemonState.Write(Paths, new DaemonState { Pid = DeadPid(), StartedAt = DateTime.UtcNow });
        var output = new StringWriter();

        var code = await DaemonCli.StopAsync(Paths, output);

        code.Should().Be(0);
        File.Exists(Paths.StateFile).Should().BeFalse();
        output.ToString().Should().Contain("not running");
    }

    [Fact]
    public async Task Status_exits_3_when_nothing_runs_and_1_for_a_stale_state_file()
    {
        (await DaemonCli.StatusAsync(Paths, TextWriter.Null)).Should().Be(3);

        DaemonState.Write(Paths, new DaemonState { Pid = DeadPid(), StartedAt = DateTime.UtcNow });
        (await DaemonCli.StatusAsync(Paths, TextWriter.Null)).Should().Be(1);
    }

    [Fact]
    public void The_daemon_is_started_detached_in_its_home_with_the_spawners_content_root()
    {
        var start = DaemonCli.DaemonStartInfo(Paths, ["--daemon", "--urls", "http://127.0.0.1:0"], contentRoot: @"C:\src\server");

        start.WorkingDirectory.Should().Be(_home);
        start.UseShellExecute.Should().BeFalse();
        start.CreateNoWindow.Should().BeTrue();
        start.ArgumentList.Should().ContainInOrder("--urls", "http://127.0.0.1:0");
        start.ArgumentList.Should().Contain(DaemonCommandLine.RunFlag).And.NotContain("--daemon");
        var i = start.ArgumentList.IndexOf("--contentRoot");
        i.Should().BeGreaterThanOrEqualTo(0);
        start.ArgumentList[i + 1].Should().Be(@"C:\src\server");
    }

    [Fact]
    public void A_daemon_resolves_a_relative_projects_path_against_its_content_root()
    {
        // rooted on whatever system runs the tests (TASK-008: the suite runs on Linux too)
        var contentRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "src", "server"));
        var elsewhere = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "data", "projects"));

        DaemonHost.AbsoluteProjectsPath("./projects", contentRoot).Should().Be(Path.Combine(contentRoot, "projects"));
        DaemonHost.AbsoluteProjectsPath(null, contentRoot).Should().Be(Path.Combine(contentRoot, "projects"));
        DaemonHost.AbsoluteProjectsPath(elsewhere, contentRoot).Should().Be(elsewhere);
    }

    [Theory]
    [InlineData(new[] { "--daemon" }, DaemonVerb.Spawn)]
    [InlineData(new[] { "--stop" }, DaemonVerb.Stop)]
    [InlineData(new[] { "--status", "--urls", "x" }, DaemonVerb.Status)]
    [InlineData(new[] { DaemonCommandLine.RunFlag, "--urls", "x" }, DaemonVerb.Run)]
    [InlineData(new[] { "--urls", "x" }, DaemonVerb.None)]
    public void The_command_line_picks_the_verb(string[] args, DaemonVerb verb)
    {
        DaemonCommandLine.Parse(args).Should().Be(verb);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("urls", "http://0.0.0.0:5000")]
    [InlineData("http_ports", "8080")]
    [InlineData("https_ports", "8443")]
    [InlineData("Kestrel:Endpoints:Http:Url", "http://localhost:5000")]
    public void A_daemon_listens_on_a_free_loopback_port_unless_an_address_is_configured(string? key, string? value)
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(key is null ? [] : [new(key, value)]).Build();

        DaemonHost.DefaultUrls(config).Should().Be(key is null ? "http://127.0.0.1:0" : null);
    }

    [Fact]
    public void The_state_file_is_readable_by_its_owner_only()
    {
        DaemonState.Write(Paths, new DaemonState { Pid = 1, StartedAt = DateTime.UtcNow, Token = "secret" });

        DaemonStateFileSecurity.IsOwnerOnly(Paths.StateFile).Should().BeTrue();
    }

    private static int DeadPid()
    {
        using var p = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "true")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = OperatingSystem.IsWindows() ? "/c exit 0" : "",
        })!;
        p.WaitForExit();
        return p.Id;
    }
}
