using System.Collections.Concurrent;
using System.Diagnostics;
using DraCode.KoboldLair.Data;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Configuration;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DraCode.KoboldLair.Tests.Telemetry;

/// <summary>
/// Every store call is traced (TASK-124): DraCode's repositories work on Birko's instrumented store wrapper, so a call
/// is a span of the "Birko.Data.Store" source, which ServiceDefaults exports to the Aspire dashboard.
/// </summary>
public class StoreTelemetryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kl-store-telemetry", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("SqLite")]
    [InlineData("InMemory")]
    public async Task A_repository_call_is_a_store_span(string provider)
    {
        Directory.CreateDirectory(_dir);
        var factory = provider == "InMemory"
            ? DataStores.Create("InMemory", "")
            : RepositoryFactory.StoreFactoryFor(new DataStorageConfig { ProjectsPath = _dir, SqLitePath = "koboldlair.db" });
        var repository = new SqlLayoutRepository(factory);
        await repository.InitializeAsync();
        var owner = Guid.NewGuid().ToString("N");
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Birko.Data.Store",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.Tags.Any(t => t.Value?.Contains("UserLayoutEntity") == true)) spans.Enqueue(activity);
            },
        };
        ActivitySource.AddActivityListener(listener);

        await repository.SaveCurrentAsync(owner, "{}");
        (await repository.GetCurrentAsync(owner)).Should().Be("{}", "the wrapped store still works");

        spans.Select(s => s.GetTagItem("birko.store.operation")?.ToString()).Should().Contain("Create").And.Contain("Read");
        // readable in the dashboard (Birko TASK-1064): named after the entity, never an assembly-qualified type
        spans.Select(s => s.DisplayName).Should().Contain("UserLayoutEntity.Read").And.Contain("UserLayoutEntity.Create");
        spans.SelectMany(s => s.TagObjects).Select(t => t.Value?.ToString() ?? "").Should().NotContain(v => v.Contains("Version=") || v.Contains("`1"));
    }
}
