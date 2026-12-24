using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Unit coverage for <see cref="RunRegistry"/> (TASK-044) — the run-status fold that backs
/// <c>GET /api/v1/runs/{id}</c>. Drives the real <see cref="RunEvents"/> and asserts the
/// Pending → Running → terminal transitions survive run completion, plus the start-failure path.
/// </summary>
public class RunRegistryTests
{
    private static readonly Guid Run = Guid.Parse("cccccccc-0000-0000-0000-000000000001");

    /// <summary>Spins until the record reaches a predicate or times out (the fold runs on a background reader).</summary>
    private static async Task WaitUntil(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    [Fact]
    public void Register_starts_a_run_in_pending_state()
    {
        var registry = new RunRegistry(new RunEvents());
        var rec = registry.Register(Run, owner: "user-a", mode: "adhoc");

        rec.State.Should().Be(RunRegistry.RunState.Pending);
        rec.Owner.Should().Be("user-a");
        rec.Mode.Should().Be("adhoc");

        var snapshot = registry.Get(Run)!;
        snapshot.RunId.Should().Be(Run);
        snapshot.State.Should().Be(RunRegistry.RunState.Pending);
        snapshot.Owner.Should().Be("user-a");
    }

    [Fact]
    public async Task Run_transitions_to_running_then_completed_and_survives_completerun()
    {
        var events = new RunEvents();
        var registry = new RunRegistry(events);
        registry.Register(Run, "user-a", "adhoc");

        events.Publish(new PlanStepUpdatedEvent { RunId = Run, StepIndex = 0, Status = StepStatus.Completed, CompletedSteps = 1, TotalSteps = 2 });
        await WaitUntil(() => registry.Get(Run)!.State == RunRegistry.RunState.Running);
        registry.Get(Run)!.State.Should().Be(RunRegistry.RunState.Running);
        registry.Get(Run)!.CompletedSteps.Should().Be(1);

        events.Publish(new RunCompletedEvent { RunId = Run, FinalStatus = KoboldStatus.Done, CompletedSteps = 2, TotalSteps = 2 });
        events.CompleteRun(Run); // event source forgets the run — the registry must retain the terminal status

        await WaitUntil(() => registry.Get(Run)!.IsTerminal);
        var rec = registry.Get(Run)!;
        rec.State.Should().Be(RunRegistry.RunState.Completed);
        rec.TotalSteps.Should().Be(2);
        rec.CompletedAt.Should().NotBeNull();
        rec.Summary.Should().Be(nameof(KoboldStatus.Done));
    }

    /// <summary>Answers once the test opens the gate, so the run is observably in flight until then.</summary>
    private sealed class GatedProvider(Task gate) : Birko.AI.Providers.ILlmProvider
    {
        public string Name => "gated";
        public Action<string, string>? MessageCallback { get; set; }

        public async Task<Birko.AI.Models.LlmResponse> SendMessageAsync(List<Birko.AI.Models.Message> messages,
            List<Birko.AI.Tools.Tool> tools, string systemPrompt, CancellationToken cancellationToken = default)
        {
            await gate;
            return new Birko.AI.Models.LlmResponse
            {
                StopReason = "end_turn",
                Content = new List<Birko.AI.Models.ContentBlock> { new() { Type = "text", Text = "done" } }
            };
        }

        public Task<Birko.AI.Models.LlmStreamingResponse> SendMessageStreamingAsync(List<Birko.AI.Models.Message> messages,
            List<Birko.AI.Tools.Tool> tools, string systemPrompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task A_run_without_a_plan_goes_pending_running_completed()
    {
        // An ad-hoc run has no plan, so no plan-step events: it read "pending" until it finished (TASK-083)
        var events = new RunEvents();
        var registry = new RunRegistry(events);
        registry.Register(Run, "user-a", "adhoc");
        var gate = new TaskCompletionSource();
        var kobold = new Kobold(new Birko.AI.Agents.CodingAgent(new GatedProvider(gate.Task),
            new Birko.AI.AgentOptions { WorkingDirectory = Directory.CreateTempSubdirectory("dracode_runregistry_").FullName, Verbose = false }), "coding");
        kobold.SetRunEventSource(events);
        kobold.AssignRunId(Run);
        kobold.AssignTask(Guid.NewGuid(), "say done");

        var work = kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2);
        try
        {
            await WaitUntil(() => registry.Get(Run)!.State == RunRegistry.RunState.Running);
            registry.Get(Run)!.State.Should().Be(RunRegistry.RunState.Running, "the Kobold is working while its LLM call is open");
        }
        finally
        {
            gate.TrySetResult();
        }
        await work;
        await WaitUntil(() => registry.Get(Run)!.IsTerminal);
        registry.Get(Run)!.State.Should().Be(RunRegistry.RunState.Completed);
    }

    [Fact]
    public async Task Run_error_event_marks_failed()
    {
        var events = new RunEvents();
        var registry = new RunRegistry(events);
        registry.Register(Run, "user-a", "project");

        events.Publish(new RunErrorEvent { RunId = Run, Message = "boom" });
        await WaitUntil(() => registry.Get(Run)!.IsTerminal);

        var rec = registry.Get(Run)!;
        rec.State.Should().Be(RunRegistry.RunState.Failed);
        rec.Summary.Should().Be("boom");
    }

    [Fact]
    public void Fail_marks_a_run_failed_when_start_never_emitted()
    {
        var registry = new RunRegistry(new RunEvents());
        registry.Register(Run, "user-a", "project");

        registry.Fail(Run, "project not found");

        var rec = registry.Get(Run)!;
        rec.State.Should().Be(RunRegistry.RunState.Failed);
        rec.Summary.Should().Be("project not found");
        rec.CompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Terminal_state_is_monotonic_late_events_do_not_resurrect_it()
    {
        var events = new RunEvents();
        var registry = new RunRegistry(events);
        registry.Register(Run, "user-a", "adhoc");

        events.Publish(new RunCompletedEvent { RunId = Run, FinalStatus = KoboldStatus.Done, CompletedSteps = 2, TotalSteps = 2 });
        await WaitUntil(() => registry.Get(Run)!.IsTerminal);

        // A stray late plan-step (or error) must NOT flip Completed back to Running/Failed (#7).
        events.Publish(new PlanStepUpdatedEvent { RunId = Run, StepIndex = 1, Status = StepStatus.Completed, CompletedSteps = 1, TotalSteps = 2 });
        events.Publish(new RunErrorEvent { RunId = Run, Message = "late" });
        await Task.Delay(50);

        var rec = registry.Get(Run)!;
        rec.State.Should().Be(RunRegistry.RunState.Completed);
        rec.Summary.Should().Be(nameof(KoboldStatus.Done));
    }

    [Fact]
    public void Get_returns_null_for_an_unknown_run()
    {
        var registry = new RunRegistry(new RunEvents());
        registry.Get(Guid.NewGuid()).Should().BeNull();
    }

    [Fact]
    public void ListByOwner_scopes_to_the_owner()
    {
        var registry = new RunRegistry(new RunEvents());
        var a1 = Guid.NewGuid(); var a2 = Guid.NewGuid(); var b1 = Guid.NewGuid();
        registry.Register(a1, "user-a", "adhoc");
        registry.Register(a2, "user-a", "project");
        registry.Register(b1, "user-b", "adhoc");

        registry.ListByOwner("user-a").Select(r => r.RunId).Should().BeEquivalentTo(new[] { a1, a2 });
        registry.ListByOwner("user-b").Select(r => r.RunId).Should().BeEquivalentTo(new[] { b1 });
    }

    [Fact]
    public async Task A_run_start_offered_from_several_threads_at_once_is_adopted_once()
    {
        // Birko's hook may be called by each of two first publishes racing on one run (TASK-131), so adoption must
        // be idempotent: one record, one subscription.
        var events = new RunEvents();
        var registry = new RunRegistry(events);
        registry.TrackUnregisteredRuns(_ => "owner");
        var runs = Enumerable.Range(0, 200).Select(_ => Guid.NewGuid()).ToList();

        foreach (var run in runs)
        {
            using var go = new Barrier(8);
            var offers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                go.SignalAndWait();
                events.RunStartedUnwatched!(new RunStartedEvent { RunId = run, ProjectId = "p-1" });
            }));
            await Task.WhenAll(offers);
        }

        runs.Select(events.SubscriberCount).Should().OnlyContain(n => n == 1);
        registry.List().Should().HaveCount(runs.Count);
    }
}
