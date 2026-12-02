using Birko.AI.Resilience.Services;
using DraCode.KoboldLair.Data;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The provider circuit breaker keeps its state in the database (TASK-128, Birko TASK-530): a circuit opened before a
/// restart is still open after it, and one reset stays closed. Every store comes from the store factory.
/// </summary>
public class CircuitBreakerPersistenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kl-breaker-{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>A breaker as a fresh process gets it: a new factory over the same database file, its state loaded.</summary>
    private async Task<ProviderCircuitBreaker> StartedAsync()
    {
        Directory.CreateDirectory(_dir);
        return await ResilienceStores.CircuitBreakerAsync(DataStores.SqLite(Path.Combine(_dir, "koboldlair.db")), NullLogger.Instance);
    }

    [Fact]
    public async Task A_circuit_opened_before_a_restart_is_still_open_after_it()
    {
        var before = await StartedAsync();
        for (var i = 0; i < 3; i++) before.RecordFailure("finstat");
        before.RecordFailure("lan2");
        await before.FlushPersistenceAsync();
        before.GetState("finstat").Should().Be(ProviderCircuitBreaker.CircuitState.Open);

        var after = await StartedAsync();

        after.GetState("finstat").Should().Be(ProviderCircuitBreaker.CircuitState.Open);
        after.CanRetry("finstat").Should().BeFalse();
        after.GetAllStates()["lan2"].Failures.Should().Be(1, "a closed circuit's failure count is kept too");
    }

    [Fact]
    public async Task A_reset_circuit_stays_closed_after_a_restart()
    {
        var before = await StartedAsync();
        for (var i = 0; i < 3; i++) before.RecordFailure("finstat");
        before.Reset("finstat");
        await before.FlushPersistenceAsync();

        (await StartedAsync()).GetState("finstat").Should().Be(ProviderCircuitBreaker.CircuitState.Closed);
    }

    [Fact]
    public async Task The_server_loads_the_stored_state_at_startup()
    {
        var projects = Path.Combine(_dir, "projects");
        WebApplicationFactory<Program> Host() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["KoboldLair:ProjectsPath"] = projects,
            }));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });

        using (var first = Host())
        {
            var breaker = first.Services.GetRequiredService<ProviderCircuitBreaker>();
            for (var i = 0; i < 3; i++) breaker.RecordFailure("finstat");
            await breaker.FlushPersistenceAsync();
        }
        SqliteConnection.ClearAllPools();

        using var second = Host();
        second.Services.GetRequiredService<ProviderCircuitBreaker>().GetState("finstat")
            .Should().Be(ProviderCircuitBreaker.CircuitState.Open);
    }
}
