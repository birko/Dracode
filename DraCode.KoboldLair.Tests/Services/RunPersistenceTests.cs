using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Runs survive a server restart (TASK-185): the registry writes a run's record when it changes and loads the records
/// at startup; a run that was in flight reads Failed with the restart as its reason, and the cap keeps its rule in the
/// database too. A "restart" here is a new registry over the same database file.
/// </summary>
public class RunPersistenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_run_store_{Guid.NewGuid():N}");
    private string DbPath => Path.Combine(_dir, "koboldlair.db");

    public RunPersistenceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private async Task<SqlRunRepository> StoreAsync()
    {
        var store = new SqlRunRepository(DbPath);
        await store.InitializeAsync();
        return store;
    }

    private static async Task WaitUntil(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    /// <summary>The server after a restart: a fresh registry over the same database, loaded.</summary>
    private async Task<RunRegistry> RestartAsync(int maxRuns = 1000)
    {
        var registry = new RunRegistry(new RunEvents(), maxRuns, await StoreAsync());
        await registry.LoadAsync();
        return registry;
    }

    [Fact]
    public async Task A_finished_run_reads_the_same_after_a_restart()
    {
        var events = new RunEvents();
        var registry = new RunRegistry(events, store: await StoreAsync());
        var run = Guid.NewGuid();
        registry.Register(run, owner: "user-a", mode: "project", projectId: "p-1", taskId: "t-1", prompt: "Write the greet module");
        events.Publish(new RunStartedEvent { RunId = run });
        events.Publish(new PlanStepUpdatedEvent { RunId = run, StepIndex = 0, Status = StepStatus.Completed, CompletedSteps = 1, TotalSteps = 2 });
        events.Publish(new RunCompletedEvent { RunId = run, FinalStatus = KoboldStatus.Done, CompletedSteps = 2, TotalSteps = 2 });
        await WaitUntil(() => registry.Get(run)!.IsTerminal);
        var before = registry.Get(run)!;
        await registry.FlushAsync();

        var after = (await RestartAsync()).Get(run);

        after.Should().NotBeNull();
        after!.Should().BeEquivalentTo(before, o => o.Using<DateTime>(c => c.Subject.Should().BeCloseTo(c.Expectation, TimeSpan.FromMilliseconds(1))).WhenTypeIs<DateTime>());
        after.State.Should().Be(RunRegistry.RunState.Completed);
        after.StartedAt.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public async Task A_run_in_flight_at_the_restart_reads_failed_with_the_restart_as_its_reason()
    {
        var events = new RunEvents();
        var registry = new RunRegistry(events, store: await StoreAsync());
        var pending = Guid.NewGuid();
        var running = Guid.NewGuid();
        registry.Register(pending, "user-a", "adhoc");
        registry.Register(running, "user-a", "adhoc");
        events.Publish(new RunStartedEvent { RunId = running });
        events.Publish(new ToolCallStartedEvent { RunId = running, ToolName = "write_file" });
        await WaitUntil(() => registry.Get(running)!.State == RunRegistry.RunState.Running);
        await registry.FlushAsync();

        var restarted = await RestartAsync();

        foreach (var id in new[] { pending, running })
        {
            var run = restarted.Get(id)!;
            run.State.Should().Be(RunRegistry.RunState.Failed);
            run.Summary.Should().Be(RunRegistry.RestartedSummary);
            run.CompletedAt.Should().NotBeNull();
        }

        (await RestartAsync()).Get(running)!.State.Should().Be(RunRegistry.RunState.Failed, "the failure is stored, not only shown");
    }

    [Fact]
    public async Task Runs_are_owner_scoped_after_a_restart_as_before()
    {
        var registry = new RunRegistry(new RunEvents(), store: await StoreAsync());
        var mine = Guid.NewGuid();
        registry.Register(mine, "user-a", "adhoc");
        registry.Register(Guid.NewGuid(), "user-b", "adhoc");
        await registry.FlushAsync();

        var restarted = await RestartAsync();

        restarted.ListByOwner("user-a").Select(r => r.RunId).Should().Equal(mine);
        restarted.List().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_pruned_run_is_deleted_from_the_database_too()
    {
        var events = new RunEvents();
        var registry = new RunRegistry(events, maxRuns: 2, store: await StoreAsync());
        var runs = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var run = Guid.NewGuid();
            runs.Add(run);
            registry.Register(run, "user-a", "adhoc");
            events.Publish(new RunErrorEvent { RunId = run, Message = $"run {i}" });
            await WaitUntil(() => registry.Get(run)!.IsTerminal);
        }
        registry.Register(Guid.NewGuid(), "user-a", "adhoc"); // over the cap: the oldest terminal run goes
        await registry.FlushAsync();

        var store = await StoreAsync();
        var stored = (await store.LoadAllAsync()).Select(r => r.RunId).ToList();

        stored.Should().HaveCount(registry.List().Count);
        stored.Should().NotContain(runs[0]);
    }

    [Fact]
    public async Task At_startup_only_the_newest_runs_up_to_the_cap_are_kept()
    {
        var store = await StoreAsync();
        var start = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
        for (var i = 0; i < ids.Count; i++)
            await store.UpsertAsync(new RunRegistry.RunRecord
            {
                RunId = ids[i], Owner = "user-a", Mode = "adhoc", StartedAt = start.AddMinutes(i),
                State = RunRegistry.RunState.Completed, CompletedAt = start.AddMinutes(i).AddSeconds(30)
            });

        var restarted = await RestartAsync(maxRuns: 3);

        restarted.List().Select(r => r.RunId).Should().Equal(ids[4], ids[3], ids[2]);
        (await (await StoreAsync()).LoadAllAsync()).Select(r => r.RunId).Should().BeEquivalentTo(new[] { ids[2], ids[3], ids[4] });
    }

    [Fact]
    public async Task A_record_is_written_only_when_it_changes()
    {
        var events = new RunEvents();
        var store = new CountingStore();
        var registry = new RunRegistry(events, store: store);
        var run = Guid.NewGuid();
        registry.Register(run, "user-a", "adhoc");
        events.Publish(new RunStartedEvent { RunId = run });
        for (var i = 0; i < 10; i++)
        {
            events.Publish(new ToolCallStartedEvent { RunId = run, ToolName = "read_file" });
            events.Publish(new ToolCallResultEvent { RunId = run, ToolName = "read_file" });
        }
        events.Publish(new RunCompletedEvent { RunId = run, FinalStatus = KoboldStatus.Done });
        await WaitUntil(() => registry.Get(run)!.IsTerminal);
        await registry.FlushAsync();

        store.Writes.Select(w => w.State).Should().Equal(
            RunRegistry.RunState.Pending, RunRegistry.RunState.Running, RunRegistry.RunState.Completed);
    }

    private sealed class CountingStore : IRunStore
    {
        public List<RunRegistry.RunRecord> Writes { get; } = new();
        public Task<IReadOnlyList<RunRegistry.RunRecord>> LoadAllAsync() => Task.FromResult<IReadOnlyList<RunRegistry.RunRecord>>(Array.Empty<RunRegistry.RunRecord>());
        public Task UpsertAsync(RunRegistry.RunRecord run) { lock (Writes) Writes.Add(run); return Task.CompletedTask; }
        public Task DeleteAsync(Guid runId) => Task.CompletedTask;
    }
}
