using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A task reopened by its checks must run the steps its revision added (TASK-267). In live runs the next run loaded the
/// finished plan instead ("Resuming from step 9/8"), "completed" it in one model call and changed nothing. The revision
/// was lost in the plan service: a run's end flushed the plan's save queue and left it dead, so the revision saved after
/// it was never written; the queue also wrote the first plan queued rather than the latest, and a load read the file
/// while a newer plan waited to be written.
/// </summary>
public class ReopenedPlanTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_reopened_{Guid.NewGuid():N}");
    private const string ProjectId = "proj-reopen";

    public ReopenedPlanTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private KoboldPlanService NewService(int debounceMs = 0)
    {
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "reopen", OwnerId = "o", Paths = { Output = _dir } });
        return new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: debounceMs);
    }

    private static KoboldImplementationPlan Finished(string taskId) => new()
    {
        ProjectId = ProjectId, TaskId = taskId, TaskDescription = "[cli-3] CLI entry point (todo.py)",
        Status = PlanStatus.Completed, CurrentStepIndex = 2,
        Steps =
        [
            new ImplementationStep { Index = 1, Title = "add", Status = StepStatus.Completed },
            new ImplementationStep { Index = 2, Title = "list", Status = StepStatus.Completed },
        ]
    };

    private static KoboldImplementationPlan Revised(KoboldImplementationPlan plan)
    {
        plan.Steps.Add(new ImplementationStep { Index = 3, Title = "catch ValueError", Status = StepStatus.Pending });
        plan.CurrentStepIndex = 2;
        plan.Status = PlanStatus.InProgress;
        return plan;
    }

    private static IEnumerable<string> Titles(KoboldImplementationPlan? plan) => plan!.Steps.Select(s => s.Title);

    /// <summary>
    /// Whether <paramref name="condition"/> came true within a generous deadline (TASK-323): a debounced write lands in
    /// milliseconds alone, but a 2-second window was exceeded under a full parallel suite and read as a lost write.
    /// </summary>
    private static async Task<bool> EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return true;
            await Task.Delay(50);
        }
        return await condition();
    }

    [Fact]
    public async Task A_revision_of_the_loaded_saved_plan_is_what_the_next_load_returns()
    {
        var taskId = Guid.NewGuid().ToString();
        var plans = NewService();
        await plans.SavePlanAsync(Finished(taskId));

        await plans.SavePlanDebouncedAsync(Revised((await plans.LoadPlanAsync(ProjectId, taskId))!));
        await plans.FlushPlanAsync(ProjectId, taskId);

        Titles(await NewService().LoadPlanAsync(ProjectId, taskId)).Should().Equal("add", "list", "catch ValueError");
    }

    [Fact]
    public async Task A_debounced_save_after_a_flush_is_still_written()
    {
        // The run's end flushes its plan; the reopen's revision comes after
        var taskId = Guid.NewGuid().ToString();
        var plans = NewService();
        var plan = Finished(taskId);
        await plans.SavePlanDebouncedAsync(plan);
        await plans.FlushPlanAsync(ProjectId, taskId);

        await plans.SavePlanDebouncedAsync(Revised(Finished(taskId)));

        // Nothing flushes after a reopen: the queue must write it on its own (a fresh service reads the store)
        var written = await EventuallyAsync(async () => (await NewService().LoadPlanAsync(ProjectId, taskId))?.Steps.Count == 3);
        written.Should().BeTrue("a flushed queue used to stay dead, and the revision after it was never written");
    }

    [Fact]
    public async Task A_load_returns_a_plan_still_waiting_to_be_written()
    {
        var taskId = Guid.NewGuid().ToString();
        var plans = NewService(debounceMs: 60_000); // nothing is written while the test runs
        await plans.SavePlanAsync(Finished(taskId));

        await plans.SavePlanDebouncedAsync(Revised(Finished(taskId)));

        Titles(await plans.LoadPlanAsync(ProjectId, taskId)).Should().Equal("add", "list", "catch ValueError");
    }

    /// <summary>TASK-388: the server's stop dropped plans still in their debounce, though the service said it wrote them.</summary>
    [Fact]
    public async Task Flushing_everything_writes_every_waiting_plan()
    {
        string[] tasks = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString()];
        var plans = NewService(debounceMs: 60_000);
        foreach (var taskId in tasks)
            await plans.SavePlanAsync(Finished(taskId));
        await plans.SavePlanDebouncedAsync(Revised(Finished(tasks[0])));
        await plans.SavePlanDebouncedAsync(Revised(Finished(tasks[1])));

        await plans.FlushAllAsync();

        var after = NewService(); // the next server
        Titles(await after.LoadPlanAsync(ProjectId, tasks[0])).Should().Equal("add", "list", "catch ValueError");
        Titles(await after.LoadPlanAsync(ProjectId, tasks[1])).Should().Equal("add", "list", "catch ValueError");
        Titles(await after.LoadPlanAsync(ProjectId, tasks[2])).Should().Equal("add", "list");
        plans.Dispose();
    }

    [Fact]
    public async Task Once_written_a_plan_is_read_back_from_the_store_not_shared_from_memory()
    {
        var taskId = Guid.NewGuid().ToString();
        var plans = NewService();
        var saved = Revised(Finished(taskId));
        await plans.SavePlanDebouncedAsync(saved);
        (await EventuallyAsync(async () => await NewService().LoadPlanAsync(ProjectId, taskId) != null))
            .Should().BeTrue("the debounced save is written");

        var loaded = await plans.LoadPlanAsync(ProjectId, taskId);

        loaded.Should().NotBeSameAs(saved, "a caller changing a loaded plan must not change another's copy behind its back");
        Titles(loaded).Should().Equal("add", "list", "catch ValueError");
    }

    [Fact]
    public async Task Coalesced_saves_write_the_latest_plan_not_the_first_queued()
    {
        var taskId = Guid.NewGuid().ToString();
        var plans = NewService(debounceMs: 60_000);
        await plans.SavePlanDebouncedAsync(Finished(taskId));        // the run's stale copy, queued first
        await plans.SavePlanDebouncedAsync(Revised(Finished(taskId))); // the revision, queued after

        await plans.FlushPlanAsync(ProjectId, taskId);

        Titles(await NewService().LoadPlanAsync(ProjectId, taskId)).Should().Equal("add", "list", "catch ValueError");
    }

    [Fact]
    public async Task The_shared_SQLite_store_keeps_everything_a_plan_carries()
    {
        // Every Drake now saves through the server's plan service and its SQLite store (TASK-267)
        var db = Path.Combine(_dir, "koboldlair.db");
        var repo = new DraCode.KoboldLair.Data.Repositories.Sql.SqlPlanRepository(db);
        await repo.InitializeAsync();
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "reopen", OwnerId = "o", Paths = { Output = _dir } });
        var taskId = Guid.NewGuid().ToString();
        var plan = Revised(Finished(taskId));
        plan.ResolutionNotes.Add(new ResolutionNote { EscalationId = "esc-1", Text = "[Escalation resolved — esc-1] catch it" });
        plan.CoherenceRevisedSteps.Add(3);
        plan.RevisedAt = new DateTime(2026, 12, 31, 8, 0, 0, DateTimeKind.Utc);
        plan.Escalations.Add(new EscalationAlert { Id = "esc-1", Type = EscalationType.WrongApproach, Summary = "Acceptance check failed" });

        await new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0, planRepository: repo).SavePlanAsync(plan);
        File.Delete(Directory.GetFiles(Path.Combine(_dir, "kobold-plans"), "*-plan.json").Single()); // only the database is left
        var back = (await new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0, planRepository: repo)
            .LoadPlanAsync(ProjectId, taskId))!;

        Titles(back).Should().Equal("add", "list", "catch ValueError");
        back.CurrentStepIndex.Should().Be(2);
        back.Status.Should().Be(PlanStatus.InProgress);
        back.ResolutionNotes.Should().ContainSingle().Which.Text.Should().Contain("catch it");
        back.CoherenceRevisedSteps.Should().Equal(3);
        back.RevisedAt.Should().Be(plan.RevisedAt);
        back.Escalations.Should().ContainSingle().Which.Summary.Should().Be("Acceptance check failed");
        back.PlanFilename.Should().NotBeNullOrEmpty("the stored copy carries the filename set before it was written");
    }

    /// <summary>Answers every turn with text and no tool call: a run that does no work.</summary>
    private sealed class Idle : Birko.AI.Providers.ILlmProvider
    {
        public List<string> Prompts { get; } = new();
        public string Name => "idle";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<Birko.AI.Models.LlmResponse> SendMessageAsync(List<Birko.AI.Models.Message> messages, List<Birko.AI.Tools.Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default)
        {
            Prompts.Add(messages.Last().GetText());
            return Task.FromResult(new Birko.AI.Models.LlmResponse
            {
                StopReason = "end_turn",
                Content = [new Birko.AI.Models.ContentBlock { Type = "text", Text = "Everything is done." }]
            });
        }

        public Task<Birko.AI.Models.LlmStreamingResponse> SendMessageStreamingAsync(List<Birko.AI.Models.Message> messages,
            List<Birko.AI.Tools.Tool> tools, string systemPrompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task A_plan_with_work_left_never_resumes_past_its_end()
    {
        // The live runs: "Resuming from step 9/8", then "All 8 steps completed" after one idle model call
        var provider = new Idle();
        var kobold = new Kobold(new Birko.AI.Agents.CodingAgent(provider,
            new Birko.AI.AgentOptions { WorkingDirectory = _dir, Verbose = false }), "python");
        var taskId = Guid.NewGuid();
        kobold.AssignTask(taskId, "[cli-3] CLI entry point (todo.py)", ProjectId);
        var plan = Revised(Finished(taskId.ToString()));
        plan.CurrentStepIndex = 3; // a saved position past the last step
        kobold.ImplementationPlan = plan;

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2);

        plan.Steps[2].Status.Should().NotBe(StepStatus.Completed, "no work was done on it");
        plan.Status.Should().NotBe(PlanStatus.Completed);
        provider.Prompts[0].Should().Contain("catch ValueError");
    }

    [Theory]
    [InlineData(1)] // a stale position on a finished step
    [InlineData(2)] // the revision's own position: the first new step
    [InlineData(3)] // a stale position past the last step
    public async Task A_reopened_run_resumed_from_its_conversation_is_told_its_plan_was_revised_and_where_to_start(int savedPosition)
    {
        var plans = NewService();
        var provider = new Idle();
        var kobold = new Kobold(new Birko.AI.Agents.CodingAgent(provider,
            new Birko.AI.AgentOptions { WorkingDirectory = _dir, Verbose = false }), "python");
        var taskId = Guid.NewGuid();
        kobold.AssignTask(taskId, "[cli-3] CLI entry point (todo.py)", ProjectId);
        var plan = Revised(Finished(taskId.ToString()));
        plan.CurrentStepIndex = savedPosition;
        plan.ResolutionNotes.Add(new ResolutionNote { EscalationId = "esc-9", Text = "[Escalation resolved — esc-9] catch the ValueError" });
        await plans.SavePlanAsync(plan);
        await plans.SaveConversationCheckpointAsync(plan, [
            new Birko.AI.Models.Message { Role = "user", Content = "work the plan" },
            new Birko.AI.Models.Message { Role = "assistant", Content = "All steps are done." }]);
        kobold.ImplementationPlan = (await plans.LoadPlanAsync(ProjectId, taskId.ToString()))!;

        await kobold.StartWorkingWithPlanAsync(plans, maxIterations: 2);

        var resume = provider.Prompts[0];
        resume.Should().Contain("catch the ValueError").And.Contain("Continue from step 3 of 3")
            .And.NotContain("server was restarted", "a reopen is not a restart");
        kobold.ImplementationPlan!.Steps[2].Status.Should().NotBe(StepStatus.Completed);
    }

    [Fact]
    public async Task An_immediate_save_is_not_overwritten_by_an_older_queued_plan()
    {
        var taskId = Guid.NewGuid().ToString();
        var plans = NewService(debounceMs: 60_000);
        await plans.SavePlanDebouncedAsync(Finished(taskId)); // queued, not yet written

        await plans.SavePlanAsync(Revised(Finished(taskId)));
        await plans.FlushPlanAsync(ProjectId, taskId);       // the queue's write comes last

        Titles(await NewService().LoadPlanAsync(ProjectId, taskId)).Should().Equal("add", "list", "catch ValueError");
    }

    [Fact]
    public void The_monitor_counts_no_progress_from_the_runs_start_never_from_an_earlier_one()
    {
        var plan = Finished("t");
        plan.Steps[1].CompletedAt = new DateTime(2026, 12, 9, 19, 0, 0, DateTimeKind.Utc);
        var started = new DateTime(2026, 12, 10, 13, 14, 15, DateTimeKind.Utc);

        DraCode.KoboldLair.Server.Services.ReasoningMonitorService.LastProgress(plan, started)
            .Should().Be(started, "a run resumed a day later has made no progress yet, but has not stalled for a day");
        DraCode.KoboldLair.Server.Services.ReasoningMonitorService.LastProgress(plan, null)
            .Should().Be(plan.Steps[1].CompletedAt!.Value);
        plan.Steps[1].CompletedAt = started.AddMinutes(3);
        DraCode.KoboldLair.Server.Services.ReasoningMonitorService.LastProgress(plan, started)
            .Should().Be(started.AddMinutes(3), "a step finished in this run is its progress");
    }
}
