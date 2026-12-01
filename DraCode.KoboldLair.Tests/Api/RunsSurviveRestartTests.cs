using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Birko.Security;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Server.Auth;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DraCode.KoboldLair.Tests.Api;

/// <summary>
/// After a server restart, <c>GET /api/v1/runs</c> and <c>GET /api/v1/runs/{id}</c> still return the runs from before
/// it, owner-scoped as before, and one that was in flight reads failed (TASK-185). The restart is a second host on the
/// same projects folder, so the same database.
/// </summary>
public class RunsSurviveRestartTests : IDisposable
{
    private const string Secret = "runs-survive-restart-tests-secret-key-0123456789";
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "kl-run-restart-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_projects, recursive: true); } catch { }
    }

    private WebApplicationFactory<Program> Host()
    {
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:Jwt:Secret"] = Secret,
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["KoboldLair:ProjectsPath"] = _projects,
        };
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
    }

    private static HttpClient ClientFor(WebApplicationFactory<Program> host, string sub)
    {
        var token = host.Services.GetRequiredService<ITokenProvider>().GenerateToken(new Dictionary<string, string>
        {
            ["sub"] = sub,
            ["scope"] = KoboldLairPermissionChecker.ViewOwn
        }).Token;
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task The_runs_from_before_a_restart_are_listed_and_found_and_the_one_in_flight_reads_failed()
    {
        var done = Guid.NewGuid();
        var inFlight = Guid.NewGuid();
        var othersRun = Guid.NewGuid();
        using (var before = Host())
        {
            var registry = before.Services.GetRequiredService<RunRegistry>();
            var events = before.Services.GetRequiredService<RunEvents>();
            registry.Register(done, "user-a", "adhoc", prompt: "Say hello");
            registry.Register(inFlight, "user-a", "adhoc", prompt: "Write the menu");
            registry.Register(othersRun, "user-b", "adhoc");
            events.Publish(new RunCompletedEvent { RunId = done, FinalStatus = Models.Agents.KoboldStatus.Done });
            events.Publish(new RunStartedEvent { RunId = inFlight });
            for (var i = 0; i < 300 && !(registry.Get(done)!.IsTerminal && registry.Get(inFlight)!.State == RunRegistry.RunState.Running); i++)
                await Task.Delay(10);
            await registry.FlushAsync();
        }

        using var after = Host();
        var client = ClientFor(after, "user-a");

        using var list = JsonDocument.Parse(await client.GetStringAsync("/api/v1/runs"));
        list.RootElement.EnumerateArray().Select(r => r.GetProperty("runId").GetGuid())
            .Should().BeEquivalentTo(new[] { done, inFlight }, "the caller's own runs, as before the restart");

        using var doneView = JsonDocument.Parse(await client.GetStringAsync($"/api/v1/runs/{done}"));
        doneView.RootElement.GetProperty("status").GetString().Should().Be("completed");
        doneView.RootElement.GetProperty("prompt").GetString().Should().Be("Say hello");

        using var inFlightView = JsonDocument.Parse(await client.GetStringAsync($"/api/v1/runs/{inFlight}"));
        inFlightView.RootElement.GetProperty("status").GetString().Should().Be("failed");
        inFlightView.RootElement.GetProperty("summary").GetString().Should().Be(RunRegistry.RestartedSummary);

        (await client.GetAsync($"/api/v1/runs/{othersRun}")).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "another caller's run stays hidden after a restart");
    }
}
