using System.Text.Json;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Orchestration.Services;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-391: a plan run moves on to a step that is still open and never restarts a finished one; a failed model call keeps
/// the plan and its finished steps for the retry; and a task without a plan runs with the run's cancellation and hears the
/// person's answers.
/// </summary>
public class PlanRunProgressTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private SqlPendingDecisionRepository _decisions = null!;
    private DrakeFactory _drakes = null!;
    private KoboldPlanService _plans = null!;
    private Project _project = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_progress_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "p", "tasks"));
        Directory.CreateDirectory(Path.Combine(_dir, "p", "workspace"));
        var db = Path.Combine(_dir, "koboldlair.db");
        _repo = new SqlProjectRepository(db);
        await _repo.InitializeAsync();
        _decisions = new SqlPendingDecisionRepository(db);
        await _decisions.InitializeAsync();
        _plans = new KoboldPlanService(_dir, projectRepository: _repo, debounceIntervalMs: 0);

        var tracker = new TaskTracker();
        tracker.AddTask("[api-1] build the endpoint");
        tracker.SaveToFile(TaskFile);
        await File.WriteAllTextAsync(SpecPath, "# p");
        _project = new Project
        {
            Name = "p", OwnerId = "o", Status = ProjectStatus.InProgress, ExecutionState = ProjectExecutionState.Running,
            Paths = { Specification = SpecPath, Output = Path.Combine(_dir, "p"), TaskFiles = { ["api"] = TaskFile } }
        };
        _project.Agents.Kobold.MaxParallel = 3;
        await _repo.AddAsync(_project);
    }

    public Task DisposeAsync()
    {
        _drakes?.RemoveAllDrakesForProject(_project.Id);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private string SpecPath => Path.Combine(_dir, "p", "specification.md");
    private string TaskFile => Path.Combine(_dir, "p", "tasks", "api-tasks.md");

    private Drake NewDrake(bool planning = true)
    {
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir, DefaultProvider = "ollama",
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new()
                }
            }
        };
        config.Planning.Enabled = planning;
        var providers = new ProviderConfigurationService(
            NullLogger<ProviderConfigurationService>.Instance, Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _drakes = new DrakeFactory(new KoboldFactory(_repo, NullLoggerFactory.Instance, config), providers, config,
            NullLoggerFactory.Instance, projectRepository: _repo, pendingDecisions: _decisions) { PlanService = _plans };
        return _drakes.CreateDrake(taskFilePath: TaskFile, drakeName: "p:api", specificationPath: SpecPath, projectId: _project.Id);
    }

    /// <summary>A plan of steps with no files, so only the model finishes one.</summary>
    private async Task<KoboldImplementationPlan> SavePlanAsync(string taskId, params StepStatus[] steps)
    {
        var plan = PlanOf(steps);
        (plan.ProjectId, plan.TaskId) = (_project.Id, taskId);
        await _plans.SavePlanAsync(plan);
        return plan;
    }

    private static KoboldImplementationPlan PlanOf(params StepStatus[] steps) => new()
    {
        ProjectId = "p", TaskId = "t", TaskDescription = "t", Status = PlanStatus.InProgress,
        Steps = steps.Select((s, i) => new ImplementationStep { Index = i + 1, Title = $"part {i + 1}", Status = s }).ToList()
    };

    private async Task<KoboldImplementationPlan> StoredAsync(string taskId) =>
        (await new KoboldPlanService(_dir, projectRepository: _repo).LoadPlanAsync(_project.Id, taskId))!;

    /// <summary>Answers each call from a script, given its number and the conversation as JSON.</summary>
    private sealed class Model(Func<int, string, CancellationToken, Task<LlmResponse>> script) : ILlmProvider
    {
        private int _calls;
        public int Calls => _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) =>
            script(Interlocked.Increment(ref _calls), JsonSerializer.Serialize(messages), cancellationToken);

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static LlmResponse Mark(int step, string status = "completed", string output = "ok") => new()
    {
        StopReason = "tool_use",
        Content =
        [
            new ContentBlock
            {
                Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = "update_plan_step",
                Input = new Dictionary<string, object> { ["step_index"] = step, ["status"] = status, ["output"] = output }
            }
        ]
    };

    private static LlmResponse Say(string text) => new() { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = text }] };
    private static LlmResponse Down() => LlmResponse.Error("HTTP 503", new LlmFailure(LlmFailureKind.ServerError, 503));

    private static Model Scripted(params LlmResponse[] replies) =>
        new((call, _, _) => Task.FromResult(call <= replies.Length ? replies[call - 1] : Say("nothing more")));

    private async Task<Kobold> RunAsync(KoboldImplementationPlan plan, ILlmProvider model)
    {
        var agent = new Birko.AI.Agents.CodingAgent(model, new Birko.AI.AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "work the plan");
        kobold.ImplementationPlan = plan;
        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10,
            allowPlanModifications: true, autoApproveModifications: true).WaitAsync(Wait);
        return kobold;
    }

    // --- SH-78: moving on ---

    [Theory]
    [InlineData("completed", StepStatus.Completed)]
    [InlineData("skipped", StepStatus.Skipped)]
    public async Task A_step_finished_out_of_order_is_not_started_again(string status, StepStatus kept)
    {
        var plan = PlanOf(StepStatus.Pending, StepStatus.Pending, StepStatus.Pending);
        var model = Scripted(Mark(2, status), Mark(1), Mark(3));

        var kobold = await RunAsync(plan, model);

        plan.Steps[1].Status.Should().Be(kept);
        plan.Steps[1].StartedAt.Should().BeNull("it was finished before the plan came to it");
        plan.Steps[2].StartedAt.Should().NotBeNull("the plan went on with the open step");
        kobold.Status.Should().Be(KoboldStatus.Done);
        model.Calls.Should().Be(3, "the run ends with the last open step");
    }

    [Fact]
    public async Task The_last_open_step_finished_ends_the_run_when_the_later_ones_were_finished_before_it()
    {
        var plan = PlanOf(StepStatus.Pending, StepStatus.Pending);
        var model = Scripted(Mark(2), Mark(1));

        var kobold = await RunAsync(plan, model);

        plan.Steps.Should().OnlyContain(s => s.Status == StepStatus.Completed);
        plan.Status.Should().Be(PlanStatus.Completed);
        kobold.Status.Should().Be(KoboldStatus.Done);
        model.Calls.Should().Be(2);
    }

    [Theory]
    // where it stands, the steps, where it goes on
    [InlineData(0, "CPP", 1)]
    [InlineData(0, "CCP", 2)]
    [InlineData(0, "CSI", 2)]
    [InlineData(2, "PCC", 0)] // an earlier step still open
    [InlineData(3, "FPCC", 1)] // an earlier open step before a failed one
    [InlineData(0, "CFP", 2)] // open work before a failed step
    [InlineData(0, "CFC", 1)] // nothing open: the failed one, which the model may still do
    [InlineData(0, "CBC", 1)] // not done because another failed
    [InlineData(0, "CCS", 3)] // all done: past the end
    [InlineData(3, "CCC", 3)]
    public void The_plan_moves_to_the_next_step_with_work_left(int from, string steps, int to)
    {
        var plan = PlanOf(steps.Select(c => c switch
        {
            'C' => StepStatus.Completed, 'S' or 'B' => StepStatus.Skipped, 'F' => StepStatus.Failed,
            'I' => StepStatus.InProgress, _ => StepStatus.Pending
        }).ToArray());
        for (var i = 0; i < steps.Length; i++)
            if (steps[i] == 'B') plan.Steps[i].Output = PlanCoherence.BlockedPrefix + " step 1";
        plan.CurrentStepIndex = from;

        plan.MoveToNextOpenStep();

        plan.CurrentStepIndex.Should().Be(to);
    }

    [Fact]
    public async Task A_run_standing_on_a_finished_step_does_not_reopen_it()
    {
        var plan = PlanOf(StepStatus.Completed, StepStatus.Completed); // its position was never moved on

        var kobold = await RunAsync(plan, Scripted(Say("All done.")));

        plan.Steps.Should().OnlyContain(s => s.Status == StepStatus.Completed && s.StartedAt == null);
        kobold.Status.Should().Be(KoboldStatus.Done);
    }

    [Fact]
    public async Task An_auto_advanced_step_passes_over_a_finished_one()
    {
        var plan = PlanOf(StepStatus.Pending, StepStatus.Pending, StepStatus.Pending);
        plan.Steps[0].FilesToCreate = ["one.txt"];
        var write = new LlmResponse
        {
            StopReason = "tool_use",
            Content =
            [
                new ContentBlock
                {
                    Type = "tool_use", Id = "w", Name = "write_file",
                    Input = new Dictionary<string, object> { ["file_path"] = "one.txt", ["content"] = "some content of the file\n" }
                }
            ]
        };

        await RunAsync(plan, Scripted(Mark(2), write, Mark(3)));

        plan.Steps[0].Metrics.AutoCompleted.Should().BeTrue();
        plan.Steps[1].Status.Should().Be(StepStatus.Completed);
        plan.Steps[1].StartedAt.Should().BeNull();
        plan.CurrentStepIndex.Should().Be(3);
    }

    [Fact]
    public async Task A_step_added_before_the_one_worked_does_not_close_it_and_a_skip_goes_on()
    {
        // TASK-398: the run followed the plan by position, which now holds another step
        static LlmResponse Modify(Dictionary<string, object> input) => new()
        {
            StopReason = "tool_use",
            Content = [new ContentBlock { Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = "modify_plan", Input = input }]
        };
        var plan = PlanOf(StepStatus.Pending, StepStatus.Pending);
        var (first, second) = (plan.Steps[0], plan.Steps[1]);
        var model = Scripted(
            Modify(new() { ["operation"] = "add", ["position"] = 1, ["title"] = "setup", ["description"] = "d", ["reason"] = "r" }),
            Modify(new() { ["operation"] = "skip", ["step_number"] = 2, ["reason"] = "r" }),
            Mark(3), Mark(1));

        var kobold = await RunAsync(plan, model);

        plan.Steps.Should().HaveCount(3);
        first.Status.Should().Be(StepStatus.Skipped);
        second.StartedAt.Should().NotBeNull("the run went on with it after the skip");
        kobold.Status.Should().Be(KoboldStatus.Done);
        model.Calls.Should().Be(4, "the run ends with the last open step");
    }

    // --- SH-80: a failed model call ---

    [Fact]
    public async Task A_failed_model_call_keeps_the_finished_steps_for_the_retry()
    {
        var drake = NewDrake();
        var task = drake.GetAllTasks()[0];
        await SavePlanAsync(task.Id, StepStatus.Pending, StepStatus.Pending);
        using (KoboldLairAgentFactory.UseProviders((_, _) => Scripted(Mark(1), Down())))
            await drake.ExecuteTaskAsync(task, "coding").WaitAsync(Wait);

        task.Status.Should().Be(TaskStatus.Failed, "the run failed all the same");
        task.ErrorMessage.Should().Contain("503");
        var kept = await StoredAsync(task.Id);
        kept.Status.Should().Be(PlanStatus.InProgress);
        kept.Steps[0].Status.Should().Be(StepStatus.Completed);
        kept.ExecutionLog.Should().Contain(e => e.Message.Contains("plan kept") && e.Message.Contains("503"));

        // The retry goes on with step 2; its planner is never asked, as the only reply left is step 2's
        await _drakes.RetryFailedTaskAsync(_project, task.Id);
        task = drake.GetAllTasks()[0];
        var retry = Scripted(Mark(2));
        using (KoboldLairAgentFactory.UseProviders((_, _) => retry))
            await drake.ExecuteTaskAsync(task, "coding").WaitAsync(Wait);

        var done = await StoredAsync(task.Id);
        done.Steps.Should().OnlyContain(s => s.Status == StepStatus.Completed);
        done.Steps[0].CompletedAt.Should().Be(kept.Steps[0].CompletedAt, "step 1 was not done again");
        retry.Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_model_call_after_a_failed_step_still_fails_the_plan()
    {
        var plan = PlanOf(StepStatus.Pending, StepStatus.Pending);

        var kobold = await RunAsync(plan, Scripted(Mark(1, "failed", "syntax error in the store"), Down()));

        kobold.Status.Should().Be(KoboldStatus.Failed);
        plan.Status.Should().Be(PlanStatus.Failed, "the next run plans afresh");
    }

    [Fact]
    public async Task A_parallel_batch_whose_model_call_failed_leaves_its_step_to_the_next_run()
    {
        var drake = NewDrake();
        var task = drake.GetAllTasks()[0];
        var plan = await SavePlanAsync(task.Id, StepStatus.Pending);
        using (KoboldLairAgentFactory.UseProviders((_, _) => Scripted(Down())))
            await drake.ExecuteTaskParallelAsync(task, plan, new StepDependencyAnalyzer(), "coding", 10, null, null, CancellationToken.None)
                .WaitAsync(Wait);
        var left = await StoredAsync(task.Id);
        left.Status.Should().Be(PlanStatus.InProgress);
        left.Steps[0].Status.Should().Be(StepStatus.InProgress, "it was started");

        using (KoboldLairAgentFactory.UseProviders((_, _) => Scripted(Mark(1))))
            await drake.ExecuteTaskParallelAsync(task, left, new StepDependencyAnalyzer(), "coding", 10, null, null, CancellationToken.None)
                .WaitAsync(Wait);

        (await StoredAsync(task.Id)).Steps[0].Status.Should().Be(StepStatus.Completed);
    }

    [Fact]
    public async Task A_parallel_batch_whose_step_failed_fails_the_stored_plan()
    {
        var drake = NewDrake();
        var task = drake.GetAllTasks()[0];
        var plan = await SavePlanAsync(task.Id, StepStatus.Pending, StepStatus.Pending);
        using (KoboldLairAgentFactory.UseProviders((_, _) => new Model((_, messages, _) =>
                   Task.FromResult(messages.Contains("tool_result") ? Say("over") : Mark(1, "failed", "syntax error")))))
            await drake.ExecuteTaskParallelAsync(task, plan, new StepDependencyAnalyzer(), "coding", 10, null, null, CancellationToken.None)
                .WaitAsync(Wait);

        (await StoredAsync(task.Id)).Status.Should().Be(PlanStatus.Failed);
    }

    // --- SH-82: a task without a plan ---

    [Fact]
    public async Task A_run_without_a_plan_stops_when_its_task_is_cancelled()
    {
        var drake = NewDrake(planning: false);
        var task = drake.GetAllTasks()[0];
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Its model call ends only when it is cancelled
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => new Model(async (_, _, token) =>
        {
            began.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Say("never");
        }));
        var run = drake.ExecuteTaskAsync(task, "coding");
        await began.Task.WaitAsync(Wait);

        await drake.CancelTaskAsync(task.Id, "not needed").WaitAsync(Wait);

        await run.WaitAsync(Wait);
        task.Status.Should().Be(TaskStatus.Cancelled);
    }

    [Fact]
    public async Task A_run_without_a_plan_stopped_by_a_shutdown_is_left_unfinished()
    {
        var drake = NewDrake(planning: false);
        var task = drake.GetAllTasks()[0];
        using var stopping = new CancellationTokenSource();
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => new Model(async (_, _, token) =>
        {
            stopping.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return Say("never");
        }));

        await drake.ExecuteTaskAsync(task, "coding", cancellationToken: stopping.Token).WaitAsync(Wait);

        task.Status.Should().Be(TaskStatus.Working, "the next start takes it up again");
        task.ErrorMessage.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_run_without_a_plan_hears_the_persons_answer_and_finishes_its_task()
    {
        var drake = NewDrake(planning: false);
        var task = drake.GetAllTasks()[0];
        var decision = new PendingDecision
        {
            ProjectId = _project.Id, TaskId = task.Id, Source = PendingDecisionSource.Escalation, Question = "Which port?",
            Resolution = "listen on 8081", ResolutionKind = PendingDecisionResolution.Answered, ResolvedAt = DateTime.UtcNow
        };
        await _decisions.CreateAsync(decision);
        var heard = "";
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => new Model((_, messages, _) =>
        {
            heard = messages;
            return Task.FromResult(Say("Built it."));
        }));

        await drake.ExecuteTaskAsync(task, "coding").WaitAsync(Wait);

        heard.Should().Contain(decision.Id).And.Contain("listen on 8081");
        task.Status.Should().Be(TaskStatus.Done, task.ErrorMessage);
    }
}
