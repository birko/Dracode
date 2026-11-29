using DraCode.KoboldLair.Data;
using DraCode.KoboldLair.Data.Entities;
using DraCode.KoboldLair.Data.Repositories.Sql;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DraCode.KoboldLair.Tests.Data;

/// <summary>
/// A time stored in UTC comes back as UTC (TASK-235): read back without its kind, <c>ToUniversalTime</c> took it for
/// local time and moved it, so usage recorded in the first hours of a UTC day (east of Greenwich) was counted on the day
/// before, in the stats overview's cost by day and at a month's start.
/// </summary>
public class StoredTimesStayUtcTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_utc_{Guid.NewGuid():N}");

    public StoredTimesStayUtcTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task A_usage_record_at_half_past_midnight_utc_reads_back_on_the_same_utc_day()
    {
        var at = new DateTime(2026, 10, 31, 0, 30, 0, DateTimeKind.Utc);
        var usage = new SqlUsageRepository(DataStores.SqLite(Path.Combine(_dir, "koboldlair.db")), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        await usage.InitializeAsync();
        await usage.RecordUsageAsync(new UsageRecordEntity { ProjectId = "p-1", Provider = "openai", Model = "m", TotalTokens = 1, EstimatedCostUsd = 1, RecordedAt = at });

        var read = (await usage.GetProjectRecordsAsync("p-1")).Single().RecordedAt;

        read.Kind.Should().Be(DateTimeKind.Utc, "a time stored as UTC is read as UTC");
        read.ToUniversalTime().Should().Be(at, "a UTC time is the same instant after a round trip, whatever the machine's zone");
        read.ToUniversalTime().Date.Should().Be(at.Date);
    }
}
