using System.Reflection;
using Birko.Data.Models;
using Birko.Data.SQL.Attributes;
using DraCode.KoboldLair.Data;
using DraCode.KoboldLair.Data.Entities;
using DraCode.KoboldLair.Data.Repositories.Sql;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DraCode.KoboldLair.Tests.Data;

/// <summary>
/// A time stored in UTC comes back as UTC (TASK-235). By Birko's rule a plain DateTime column is a wall clock, read back
/// Unspecified, and <c>ToUniversalTime</c> then took it for local time and moved it, so usage recorded in the first hours
/// of a UTC day (east of Greenwich) was counted on the day before. Every DraCode time is a moment, so every one is
/// declared <see cref="UtcField"/>; the log model's own times are Birko's (TASK-1027).
/// </summary>
public class StoredTimesStayUtcTests : IDisposable
{
    private static readonly DateTime HalfPastMidnight = new(2026, 10, 31, 0, 30, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_utc_{Guid.NewGuid():N}");

    public StoredTimesStayUtcTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static IEnumerable<Type> Entities() => typeof(UsageRecordEntity).Assembly.GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(AbstractModel).IsAssignableFrom(t)
                    && t.Namespace == typeof(UsageRecordEntity).Namespace);

    private static IEnumerable<PropertyInfo> Times(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => (p.PropertyType == typeof(DateTime) || p.PropertyType == typeof(DateTime?)) && p.CanWrite
                    && p.GetCustomAttribute<IgnoreField>() == null);

    [Fact]
    public void Every_time_a_DraCode_entity_stores_is_declared_a_moment()
    {
        var plain = Entities().SelectMany(t => Times(t).Where(p => p.GetCustomAttribute<UtcField>() == null).Select(p => $"{t.Name}.{p.Name}")).ToList();

        plain.Should().BeEmpty("a DateTime without [UtcField] is read back as a wall clock and shifted by ToUniversalTime");
    }

    [Fact]
    public async Task A_usage_record_at_half_past_midnight_utc_reads_back_on_the_same_utc_day()
    {
        var usage = new SqlUsageRepository(DataStores.SqLite(Path.Combine(_dir, "koboldlair.db")), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        await usage.InitializeAsync();
        await usage.RecordUsageAsync(new UsageRecordEntity { ProjectId = "p-1", Provider = "openai", Model = "m", TotalTokens = 1, EstimatedCostUsd = 1, RecordedAt = HalfPastMidnight });

        var read = (await usage.GetProjectRecordsAsync("p-1")).Single();

        read.RecordedAt.Kind.Should().Be(DateTimeKind.Utc, "a time stored as UTC is read as UTC");
        read.RecordedAt.ToUniversalTime().Should().Be(HalfPastMidnight, "the same instant after a round trip, whatever the machine's zone");
        read.UpdatedAt.Kind.Should().Be(DateTimeKind.Utc, "the log model's own times too (Birko TASK-1027)");
    }

    [Fact]
    public async Task Every_entitys_times_read_back_as_the_same_utc_instant()
    {
        var factory = DataStores.SqLite(Path.Combine(_dir, "every.db"));
        var roundTrip = typeof(StoredTimesStayUtcTests).GetMethod(nameof(RoundTripAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
        var wrong = new List<string>();
        foreach (var type in Entities().Where(t => Times(t).Any()))
            wrong.AddRange(await (Task<List<string>>)roundTrip.MakeGenericMethod(type).Invoke(null, [factory])!);

        wrong.Should().BeEmpty();
    }

    private static async Task<List<string>> RoundTripAsync<T>(Birko.Data.Stores.IStoreFactory factory) where T : AbstractModel, new()
    {
        var entity = new T();
        foreach (var p in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
        {
            if (p.PropertyType == typeof(string) && p.GetValue(entity) is null or "") p.SetValue(entity, "x");
            if (p.PropertyType == typeof(DateTime) || p.PropertyType == typeof(DateTime?)) p.SetValue(entity, HalfPastMidnight);
        }
        var store = factory.GetAsyncStore<T>();
        await store.InitAsync();
        await store.CreateAsync(entity);
        var read = (await store.ReadAsync(entity.Guid!.Value))!;
        return Times(typeof(T))
            .Select(p => (p, value: p.GetValue(read) as DateTime?))
            .Where(x => x.value is not { Kind: DateTimeKind.Utc } || x.value.Value != HalfPastMidnight)
            .Select(x => $"{typeof(T).Name}.{x.p.Name} read back {x.value:O} ({x.value?.Kind})")
            .ToList();
    }
}
