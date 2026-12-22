using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-311 (CR-43): the basic plan path is gone, and with it what <c>Planning:UseEnhancedExecution</c> chose. A
/// configuration still setting it false is told at startup that it is ignored, rather than silently getting the plan
/// run it had turned off.
/// </summary>
public class RetiredEnhancedExecutionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_retired_{Guid.NewGuid():N}");

    public RetiredEnhancedExecutionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class Recorder : ILoggerProvider, ILogger
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
        public void Dispose() { }
    }

    private async Task<Recorder> FactoryWith(bool? useEnhancedExecution)
    {
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            Planning = new PlanningConfiguration { UseEnhancedExecution = useEnhancedExecution },
        };
        var repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await repo.InitializeAsync();
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        var recorder = new Recorder();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(recorder).SetMinimumLevel(LogLevel.Trace));
        _ = new DrakeFactory(new KoboldFactory(repo, NullLoggerFactory.Instance, config), providers, config, loggers,
            projectRepository: repo);
        return recorder;
    }

    [Fact]
    public async Task A_configuration_still_turning_it_off_is_warned_that_it_is_ignored()
    {
        var recorder = await FactoryWith(useEnhancedExecution: false);

        recorder.Entries.Should().Contain(e => e.Level == LogLevel.Warning
            && e.Text.Contains("UseEnhancedExecution") && e.Text.Contains("ignored"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task Leaving_it_out_or_on_says_nothing(bool? useEnhancedExecution)
    {
        var recorder = await FactoryWith(useEnhancedExecution);

        recorder.Entries.Should().NotContain(e => e.Text.Contains("UseEnhancedExecution"));
    }
}
