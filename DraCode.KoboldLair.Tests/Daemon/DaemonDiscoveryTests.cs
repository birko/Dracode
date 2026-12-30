using System.Diagnostics;
using System.Net;
using DraCode.KoboldLair.Discovery;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Daemon;

/// <summary>
/// Clients and the daemon (TASK-049): the daemon lets in only its owner's token (from daemon.json, readable by its owner
/// only), or a valid JWT when JWT is on, and never the open loopback bypass; <see cref="LocalDaemon"/> finds it, starts
/// one when there is none (two at once end up on one daemon), and steps aside for an explicit server address.
/// </summary>
public class DaemonDiscoveryTests : DaemonProcessTestBase
{
    private DaemonSpawnOptions Spawn(Dictionary<string, string?>? extra = null) => new()
    {
        ServerExecutable = ServerExecutable,
        WorkingDirectory = ServerFolder,
        Paths = Paths,
        Environment = BaseEnvironment(extra),
    };

    private async Task<DaemonState> StartAsync(Dictionary<string, string?>? extra = null)
    {
        var started = await ServerInAsync(ServerFolder, extra ?? [], "--daemon");
        started.Code.Should().Be(0, started.Output);
        return DaemonState.Read(Paths)!;
    }

    [Fact]
    public async Task The_daemon_answers_only_its_token_by_header_or_query()
    {
        var state = await StartAsync();
        try
        {
            using var none = Client(state, token: null);
            (await none.GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "JWT is off, so nothing else gets in");
            (await none.GetAsync("/api/v1/whoami")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            using var wrong = Client(state, token: "not-the-token");
            (await wrong.GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // Signed with the public development secret, which a daemon with JWT off and no secret set reads tokens with
            using var signed = Client(state, new Birko.Security.Jwt.JwtTokenProvider(new Birko.Security.TokenOptions
            {
                Secret = "KoboldLair-Development-Secret-Key-Do-Not-Use-In-Production!", Issuer = "KoboldLair", Audience = "KoboldLair", ExpirationMinutes = 5
            }).GenerateToken(new Dictionary<string, string> { ["sub"] = Guid.NewGuid().ToString(), ["scope"] = "*" }).Token);
            (await signed.GetAsync("/api/v1/projects")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            using var owner = Client(state);
            (await owner.GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await owner.GetAsync("/api/v1/projects")).StatusCode.Should().Be(HttpStatusCode.OK, "the API is there with JWT off too (TASK-380)");

            (await none.GetAsync($"/?token={Uri.EscapeDataString(state.Token!)}")).StatusCode.Should().Be(HttpStatusCode.OK,
                "a socket client passes it in the query");
        }
        finally { await StopAsync(); }
    }

    [Fact]
    public async Task With_JWT_on_the_open_loopback_bypass_is_ignored_and_the_token_acts_with_every_permission()
    {
        var state = await StartAsync(new()
        {
            ["Authentication__Jwt__Enabled"] = "true",
            ["Authentication__Jwt__Secret"] = "test-secret-key-at-least-32-characters-long-xyz",
            ["Authentication__Daemon__LoopbackBypass"] = "true",
        });
        try
        {
            using var none = Client(state, token: null);
            (await none.GetAsync("/api/v1/whoami")).StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                "the daemon never uses the open bypass: every local user could reach it");

            using var owner = Client(state);
            (await owner.GetAsync("/api/v1/whoami")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally { await StopAsync(); }
    }

    [Fact]
    public async Task TryFindLocalDaemon_finds_a_running_daemon_with_its_address_and_token()
    {
        (await LocalDaemon.TryFindLocalDaemonAsync(Paths)).Should().BeNull("none runs");

        var state = await StartAsync();
        try
        {
            var found = await LocalDaemon.TryFindLocalDaemonAsync(Paths);

            found.Should().NotBeNull();
            found!.Pid.Should().Be(state.Pid);
            found.BaseAddress.Should().Be(new Uri($"http://127.0.0.1:{state.Port}/"));
            found.Token.Should().Be(state.Token);
            found.ServerVersion.Should().Be(state.ServerVersion);
        }
        finally { await StopAsync(); }
    }

    [Fact]
    public async Task After_a_kill_the_stale_state_is_not_a_daemon_and_spawning_starts_a_new_one()
    {
        var first = await StartAsync();
        using (var process = Process.GetProcessById(first.Pid))
        {
            process.Kill(entireProcessTree: true); // kill -9: no graceful stop, the state file stays
            process.WaitForExit();
        }
        DaemonState.Inspect(Paths).Kind.Should().Be(DaemonStatusKind.Stale);
        (await LocalDaemon.TryFindLocalDaemonAsync(Paths)).Should().BeNull("a stale file is not a daemon");

        var spawned = await LocalDaemon.SpawnLocalDaemonAsync(Spawn());
        try
        {
            spawned.Pid.Should().NotBe(first.Pid);
            (await LocalDaemon.TryFindLocalDaemonAsync(Paths))!.Pid.Should().Be(spawned.Pid);
        }
        finally { await StopAsync(); }
    }

    [Fact]
    public async Task Two_spawns_at_once_end_up_on_one_daemon()
    {
        var results = await Task.WhenAll(LocalDaemon.SpawnLocalDaemonAsync(Spawn()), LocalDaemon.SpawnLocalDaemonAsync(Spawn()));
        try
        {
            results[0].Pid.Should().Be(results[1].Pid, "the lock's loser connects to the winner");
            var status = DaemonState.Inspect(Paths);
            status.Kind.Should().Be(DaemonStatusKind.Running);
            status.State!.Pid.Should().Be(results[0].Pid);
        }
        finally { await StopAsync(); }
    }

    [Fact]
    public async Task ConnectAsync_finds_or_spawns_the_local_daemon_unless_a_server_is_named()
    {
        var named = await LocalDaemon.ConnectAsync("https://koboldlair.example/", "a-jwt", Spawn());
        named.BaseAddress.Should().Be(new Uri("https://koboldlair.example/"));
        named.Token.Should().Be("a-jwt");
        named.IsLocalDaemon.Should().BeFalse();
        Directory.Exists(Home).Should().BeFalse("a named server is used as it is: no lookup, no spawn");

        var local = await LocalDaemon.ConnectAsync(null, null, Spawn());
        try
        {
            local.IsLocalDaemon.Should().BeTrue();
            var again = await LocalDaemon.ConnectAsync(null, null, Spawn());
            again.BaseAddress.Should().Be(local.BaseAddress, "the second call finds the first one's daemon");
            again.Token.Should().Be(local.Token);

            using var http = new HttpClient { BaseAddress = local.BaseAddress };
            http.DefaultRequestHeaders.Authorization = new("Bearer", local.Token);
            (await http.GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally { await StopAsync(); }
    }

    [Fact]
    public async Task Stop_force_kills_at_once_and_cleans_up()
    {
        var state = await StartAsync();
        using var process = Process.GetProcessById(state.Pid);

        var forced = await ServerAsync("--stop", "--force");

        forced.Code.Should().Be(0, forced.Output);
        forced.Output.Should().Contain("killed");
        process.WaitForExit(TimeSpan.FromSeconds(5)).Should().BeTrue();
        File.Exists(Paths.StateFile).Should().BeFalse();
    }
}
