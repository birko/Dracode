using Birko.AI.Resilience.Stores;
using DraCode.KoboldLair.Data;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DraCode.KoboldLair.Tests.Data;

/// <summary>
/// Usage records on Birko's store (TASK-128, Birko TASK-530/1047): recorded in <c>AiUsageRecords</c> through the store
/// factory and read back after a restart; the history DraCode kept in <c>usage_records</c> is dropped, as the person
/// chose (start fresh), and dropping again when it is gone is harmless.
/// </summary>
public class UsageStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kl-usage-{Guid.NewGuid():N}");
    private string Db => Path.Combine(_dir, "koboldlair.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private async Task<IUsageRepository> StartedAsync()
    {
        Directory.CreateDirectory(_dir);
        return await ResilienceStores.UsageAsync(DataStores.SqLite(Db));
    }

    private List<string> Tables()
    {
        using var connection = new SqliteConnection($"Data Source={Db}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        using var reader = command.ExecuteReader();
        var tables = new List<string>();
        while (reader.Read()) tables.Add(reader.GetString(0));
        return tables;
    }

    [Fact]
    public async Task The_old_usage_table_is_dropped_and_usage_is_recorded_in_the_new_one()
    {
        Directory.CreateDirectory(_dir);
        using (var connection = new SqliteConnection($"Data Source={Db}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE usage_records (Guid TEXT, Provider TEXT, EstimatedCostUsd REAL); " +
                                  "INSERT INTO usage_records VALUES ('x', 'openai', 12.5);";
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var usage = await StartedAsync();
        await usage.RecordUsageAsync(new UsageRecordEntity
        {
            Provider = "finstat", Model = "m", TotalTokens = 10, EstimatedCostUsd = 0.25, ProjectId = "p-1",
            RecordedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });

        Tables().Should().NotContain("usage_records", "the old history is dropped").And.Contain("AiUsageRecords");
        (await usage.GetProjectSpendAsync("p-1")).Should().Be(0.25, "only what was recorded since counts");
    }

    [Fact]
    public async Task Usage_reads_back_after_a_restart_and_starting_again_drops_nothing_new()
    {
        var before = await StartedAsync();
        var at = DateTime.UtcNow;
        await before.RecordUsageAsync(new UsageRecordEntity
        {
            Provider = "finstat", Model = "m", TotalTokens = 7, EstimatedCostUsd = 1.5, ProjectId = "p-1",
            RecordedAt = at, CreatedAt = at, UpdatedAt = at,
        });
        SqliteConnection.ClearAllPools();

        var after = await StartedAsync();

        var record = (await after.GetProjectRecordsAsync("p-1")).Should().ContainSingle().Subject;
        record.TotalTokens.Should().Be(7);
        record.RecordedAt.Kind.Should().Be(DateTimeKind.Utc);
        (await after.GetSpendByProjectAsync()).Should().ContainKey("p-1").WhoseValue.Should().Be(1.5);
    }
}
