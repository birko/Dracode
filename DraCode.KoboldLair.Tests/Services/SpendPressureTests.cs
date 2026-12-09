using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Resilience.Services;
using Birko.AI.Tools;
using Birko.AI.Orchestration.Models;
using Birko.AI.Resilience.Configuration;
using Birko.AI.Resilience.Stores;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Real spend in reflection (TASK-027), on when <c>Reflection:SpendAware</c> and cost tracking are. The rule: a budget at least 80% used while progress is under half the spent share
/// is spend running ahead of progress, which reflect and the monitor escalate as NeedsSplit with that evidence. A
/// Kobold's model calls record the task they serve, so its spend can be summed per task.
/// </summary>
public class SpendPressureTests
{
    [Theory]
    [InlineData(8.0, 10.0, 30, true)]    // 80% spent at 30% progress
    [InlineData(9.5, 10.0, 47, true)]    // 95% spent, under half of it
    [InlineData(8.0, 10.0, 40, false)]   // 80% spent at 40%: exactly half, not under
    [InlineData(7.9, 10.0, 5, false)]    // under 80% spent
    [InlineData(20.0, 0, 5, false)]      // no budget
    public void Spend_runs_ahead_of_progress(double spent, double budget, int progress, bool ahead)
    {
        var pressure = SpendPressure.Assess(new SpendSnapshot(spent, budget, "task"), progress);

        pressure.IsAhead.Should().Be(ahead);
    }

    [Fact]
    public void The_evidence_names_the_spend_the_budget_and_the_progress()
    {
        var pressure = SpendPressure.Assess(new SpendSnapshot(8.12, 10, "task"), 30);

        pressure.Evidence.Should().Be("task budget 81% used ($8.12 of $10.00) at 30% progress");
    }

    private sealed class Silent : ILlmProvider
    {
        public string Name => "silent";
        public Action<string, string>? MessageCallback { get; set; }
        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = new List<ContentBlock>() });
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void A_Kobolds_model_calls_record_the_task_it_takes()
    {
        var tracked = new TrackedLlmProvider(new Silent(), null, null, null) { ProjectId = "p-1" };
        var kobold = new Kobold(new CodingAgent(tracked, new AgentOptions { WorkingDirectory = Path.GetTempPath() }), "coding");
        var taskId = Guid.NewGuid();

        kobold.AssignTask(taskId, "work", "p-1");

        tracked.TaskId.Should().Be(taskId.ToString());
    }

    // --- What a task is measured by ---

    [Fact]
    public void A_task_budget_measures_the_task_by_itself()
    {
        var spend = TaskSpend.Measure(3, 50, new BudgetConfiguration { TaskBudgetUsd = 4, ProjectBudgetUsd = 100 });

        spend.Should().Be(new SpendSnapshot(3, 4, "task"));
    }

    [Fact]
    public void Without_one_the_task_is_measured_by_what_the_project_budget_had_left_for_it()
    {
        // The project spent $50, $3 of it on this task: $47 by other work, so $53 was left for this task
        var spend = TaskSpend.Measure(3, 50, new BudgetConfiguration { ProjectBudgetUsd = 100 });

        spend.Should().Be(new SpendSnapshot(3, 53, "project's remaining"));
        spend.Describe(10).Should().StartWith("project's remaining budget 6% used ($3.00 of $53.00)");
    }

    [Fact]
    public void Spend_before_the_baseline_is_not_the_tasks_but_still_used_the_projects_budget()
    {
        TaskSpend.Measure(5, 20, new BudgetConfiguration { TaskBudgetUsd = 4 }, baselineUsd: 3)
            .Should().Be(new SpendSnapshot(2, 4, "task"));
        // $20 spent in the project, $2 of it by the task since its baseline: $18 used elsewhere, $12 left of $30
        TaskSpend.Measure(5, 20, new BudgetConfiguration { ProjectBudgetUsd = 30 }, baselineUsd: 3)
            .Should().Be(new SpendSnapshot(2, 12, "project's remaining"));
        // A baseline above what is recorded (records removed meanwhile) is nothing spent, not a negative spend
        TaskSpend.Measure(3, 3, new BudgetConfiguration { TaskBudgetUsd = 4 }, baselineUsd: 5)
            .Should().Be(new SpendSnapshot(0, 4, "task"));
    }

    [Fact]
    public void A_project_budget_other_work_overspent_leaves_this_task_nothing()
    {
        TaskSpend.Measure(1, 120, new BudgetConfiguration { ProjectBudgetUsd = 100 }).BudgetUsd.Should().Be(0);
    }

    [Fact]
    public void With_no_budget_the_spend_is_shown_and_never_ahead()
    {
        var spend = TaskSpend.Measure(2.5, 9, new BudgetConfiguration());

        spend.Should().Be(new SpendSnapshot(2.5, 0, "task"));
        SpendPressure.Assess(spend, 0).Should().Be(new SpendPressure(false, "$2.50 spent on this task (no task budget)"));
    }

    private static async Task<CostTrackingService> TrackerWith(params (string Project, string? Task, double Cost)[] usage)
    {
        var repo = await ResilienceStores.UsageAsync(DataStores.Create("InMemory", ""));
        foreach (var (project, task, cost) in usage)
            await repo.RecordUsageAsync(new UsageRecordEntity
            {
                ProjectId = project, TaskId = task, Provider = "p", Model = "m", EstimatedCostUsd = cost,
                RecordedAt = DateTime.UtcNow.AddMinutes(-1)
            });
        return new CostTrackingService(new CostTrackingConfiguration { Enabled = true }, NullLogger<CostTrackingService>.Instance, repo);
    }

    [Fact]
    public async Task The_tracker_gives_the_tasks_and_the_projects_spend()
    {
        var tracker = await TrackerWith(("p-1", "t-1", 2), ("p-1", "t-1", 1), ("p-1", "t-2", 10), ("p-1", null, 4), ("p-2", "t-1", 50));

        var byProject = await TaskSpend.ReadAsync(tracker, new BudgetConfiguration { ProjectBudgetUsd = 40 }, "p-1", "t-1");
        var byTask = await TaskSpend.ReadAsync(tracker, new BudgetConfiguration { TaskBudgetUsd = 5 }, "p-1", "t-1");

        byProject.Should().Be(new SpendSnapshot(3, 40 - 14, "project's remaining"), "the project's other work spent $14");
        byTask.Should().Be(new SpendSnapshot(3, 5, "task"));
    }

    // --- Off unless asked for ---

    [Theory]
    [InlineData(false, true, true)]   // spend-aware reflection off (the default)
    [InlineData(true, false, true)]   // cost tracking off
    [InlineData(true, true, false)]   // no cost tracker
    public void The_spend_reader_is_off_unless_spend_awareness_and_cost_tracking_are_on(bool spendAware, bool tracking, bool hasTracker)
    {
        var config = new KoboldLairConfiguration
        {
            Reflection = new ReflectionConfiguration { SpendAware = spendAware },
            CostTracking = new CostTrackingConfiguration { Enabled = tracking }
        };
        var tracker = hasTracker
            ? new CostTrackingService(config.CostTracking, NullLogger<CostTrackingService>.Instance)
            : null;

        DrakeFactory.SpendReaderFor(config, tracker).Should().BeNull();
    }

    [Fact]
    public async Task With_both_on_the_reader_measures_by_the_live_budget()
    {
        var tracker = await TrackerWith(("p-1", "t-1", 3));
        var config = new KoboldLairConfiguration
        {
            Reflection = new ReflectionConfiguration { SpendAware = true },
            CostTracking = new CostTrackingConfiguration { Enabled = true }
        };
        var read = DrakeFactory.SpendReaderFor(config, tracker)!;
        config.CostTracking.Budget.TaskBudgetUsd = 4; // set in Settings after the Drake was made

        (await read("p-1", "t-1", 0, default)).Should().Be(new SpendSnapshot(3, 4, "task"));
        (await read("p-1", "t-1", 1, default)).Should().Be(new SpendSnapshot(2, 4, "task"), "spend before the baseline is not counted");
    }

    [Fact]
    public void A_Kobold_reads_the_spend_of_its_own_task_and_none_before_it_has_one()
    {
        var kobold = new Kobold(new CodingAgent(new Silent(), new AgentOptions { WorkingDirectory = Path.GetTempPath() }), "coding");
        var asked = new List<(string, string)>();
        kobold.SpendReader = (project, task, _) => { asked.Add((project, task)); return Task.FromResult<SpendSnapshot?>(null); };

        kobold.SpendLookup().Should().BeNull("it has no task yet");

        var taskId = Guid.NewGuid();
        kobold.AssignTask(taskId, "work", "p-1");
        kobold.SpendLookup()!(default);

        asked.Should().Equal(("p-1", taskId.ToString()));
    }

    [Fact]
    public void Without_a_reader_a_Kobold_has_no_spend_lookup()
    {
        var kobold = new Kobold(new CodingAgent(new Silent(), new AgentOptions { WorkingDirectory = Path.GetTempPath() }), "coding");
        kobold.AssignTask(Guid.NewGuid(), "work", "p-1");

        kobold.SpendLookup().Should().BeNull();
    }

    [Fact]
    public async Task Drake_hands_each_Kobold_its_spend_reader()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dracode_spend_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var projects = new SqlProjectRepository(Path.Combine(dir, "koboldlair.db"));
            await projects.InitializeAsync();
            var kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
            {
                ProjectsPath = dir,
                DefaultProvider = "ollama",
                Providers = new()
                {
                    new ProviderConfig
                    {
                        Name = "ollama", Type = "ollama", DefaultModel = "m1",
                        IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new()
                    }
                }
            });
            var baselines = new List<double>();
            Func<string, string, double, CancellationToken, Task<SpendSnapshot?>> reader =
                (_, _, b, _) => { baselines.Add(b); return Task.FromResult<SpendSnapshot?>(null); };
            var tracker = new TaskTracker();
            var task = tracker.AddTask("[t-1] Print hello");
            task.SpendBaselineUsd = 1.25;
            var drake = new Drake(kobolds, tracker, Path.Combine(dir, "tasks", "a-tasks.md"), "ollama") { SpendReader = reader };

            var kobold = await drake.SummonKoboldAsync(task, "python");
            await kobold!.SpendReader!("p", task.Id, default);

            baselines.Should().Equal(1.25);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // --- reflect ---

    private static KoboldImplementationPlan Plan(int done = 1, int of = 4)
    {
        var plan = new KoboldImplementationPlan { ProjectId = "p", TaskId = "t" };
        for (var i = 1; i <= of; i++)
            plan.Steps.Add(new ImplementationStep { Index = i, Title = $"s{i}", Status = i <= done ? StepStatus.Completed : StepStatus.Pending });
        return plan;
    }

    private static Dictionary<string, object> Reflect(int confidence = 80) => new()
    {
        ["progress_percent"] = 50, ["confidence_percent"] = confidence, ["decision"] = "continue", ["blockers"] = "none"
    };

    private static ReflectionTool Tool(KoboldImplementationPlan plan, List<EscalationAlert> alerts,
        Func<CancellationToken, Task<SpendSnapshot?>>? spend) =>
        new(plan, null, null, "p", "t", Guid.NewGuid(), "coding", alerts.Add, null, spendLookup: spend);

    [Fact]
    public async Task Reflect_escalates_NeedsSplit_when_spend_runs_ahead_of_progress()
    {
        var alerts = new List<EscalationAlert>();
        var tool = Tool(Plan(done: 1, of: 4), alerts, _ => Task.FromResult<SpendSnapshot?>(new SpendSnapshot(9, 10, "task")));

        var reply = await tool.ExecuteAsync("", Reflect());

        reply.Should().Contain("Spend: task budget 90% used ($9.00 of $10.00) at 25% progress");
        alerts.Should().ContainSingle().Which.Should().Match<EscalationAlert>(a =>
            a.Type == EscalationType.NeedsSplit
            && a.Summary == "Spend ahead of progress: task budget 90% used ($9.00 of $10.00) at 25% progress");
    }

    [Fact]
    public async Task Reflect_raises_one_spend_escalation_per_run_and_keeps_showing_the_spend()
    {
        var alerts = new List<EscalationAlert>();
        var spent = 8.0;
        var tool = Tool(Plan(done: 0), alerts, _ => Task.FromResult<SpendSnapshot?>(new SpendSnapshot(spent, 10, "task")));

        await tool.ExecuteAsync("", Reflect());
        spent = 9.5;
        var second = await tool.ExecuteAsync("", Reflect());

        alerts.Should().ContainSingle("the alert stands until Drake answers it");
        second.Should().Contain("Spend: task budget 95% used");
    }

    [Fact]
    public async Task A_later_run_of_the_same_plan_does_not_raise_it_again_and_a_new_plan_may()
    {
        var alerts = new List<EscalationAlert>();
        Func<CancellationToken, Task<SpendSnapshot?>> ahead = _ => Task.FromResult<SpendSnapshot?>(new SpendSnapshot(9, 10, "task"));
        var plan = Plan(done: 0);
        await Tool(plan, alerts, ahead).ExecuteAsync("", Reflect());

        await Tool(plan, alerts, ahead).ExecuteAsync("", Reflect()); // the next run, same plan
        alerts.Should().ContainSingle();

        await Tool(Plan(done: 0), alerts, ahead).ExecuteAsync("", Reflect()); // a reshape's fresh plan
        alerts.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_earlier_escalation_for_another_reason_does_not_hide_the_spend_one()
    {
        var alerts = new List<EscalationAlert>();
        var plan = Plan(done: 0);
        await Tool(plan, alerts, _ => Task.FromResult<SpendSnapshot?>(new SpendSnapshot(1, 10, "task"))).ExecuteAsync("", Reflect(confidence: 10));

        await Tool(plan, alerts, _ => Task.FromResult<SpendSnapshot?>(new SpendSnapshot(9, 10, "task"))).ExecuteAsync("", Reflect());

        alerts.Select(a => a.Type).Should().Equal(EscalationType.WrongApproach, EscalationType.NeedsSplit);
    }

    [Fact]
    public async Task Another_reason_still_escalates_after_the_spend_one()
    {
        var alerts = new List<EscalationAlert>();
        var tool = Tool(Plan(done: 0), alerts, _ => Task.FromResult<SpendSnapshot?>(new SpendSnapshot(9, 10, "task")));

        await tool.ExecuteAsync("", Reflect());
        await tool.ExecuteAsync("", Reflect(confidence: 10));

        alerts.Select(a => a.Type).Should().Equal(EscalationType.NeedsSplit, EscalationType.WrongApproach);
    }

    [Fact]
    public async Task With_reflection_escalation_off_a_later_reflection_is_not_held_back()
    {
        // Nothing was raised, so turning escalation on mid-run is not blocked by a spend alert that never went out
        var alerts = new List<EscalationAlert>();
        var config = new ReflectionConfiguration { Enabled = false };
        var tool = new ReflectionTool(Plan(done: 0), null, null, "p", "t", Guid.NewGuid(), "coding", alerts.Add, config,
            spendLookup: _ => Task.FromResult<SpendSnapshot?>(new SpendSnapshot(9, 10, "task")));

        await tool.ExecuteAsync("", Reflect());
        config.Enabled = true;
        await tool.ExecuteAsync("", Reflect());

        alerts.Should().ContainSingle().Which.Type.Should().Be(EscalationType.NeedsSplit);
    }

    [Fact]
    public async Task Reflect_shows_spend_that_keeps_pace_and_raises_nothing()
    {
        var alerts = new List<EscalationAlert>();
        var tool = Tool(Plan(done: 2, of: 4), alerts, _ => Task.FromResult<SpendSnapshot?>(new SpendSnapshot(9, 10, "task")));

        var reply = await tool.ExecuteAsync("", Reflect());

        reply.Should().Contain("Spend: task budget 90% used ($9.00 of $10.00) at 50% progress");
        alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_reason_to_escalate_keeps_its_own_kind()
    {
        var alerts = new List<EscalationAlert>();
        var tool = Tool(Plan(done: 0), alerts, _ => Task.FromResult<SpendSnapshot?>(new SpendSnapshot(9, 10, "task")));

        await tool.ExecuteAsync("", Reflect(confidence: 10));

        alerts.Should().ContainSingle().Which.Type.Should().Be(EscalationType.WrongApproach);
    }

    [Fact]
    public async Task Without_a_spend_lookup_reflect_is_as_before()
    {
        var alerts = new List<EscalationAlert>();

        var reply = await Tool(Plan(done: 0), alerts, null).ExecuteAsync("", Reflect());

        reply.Should().NotContain("Spend:");
        alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_spend_lookup_that_fails_is_left_out()
    {
        var alerts = new List<EscalationAlert>();
        var tool = Tool(Plan(done: 0), alerts, _ => throw new InvalidOperationException("database down"));

        var reply = await tool.ExecuteAsync("", Reflect());

        reply.Should().StartWith("Reflection recorded").And.NotContain("Spend:");
        alerts.Should().BeEmpty();
    }

    // --- The monitor ---

    [Fact]
    public void The_monitor_names_a_budget_concern_only_when_spend_runs_ahead()
    {
        var plan = Plan(done: 1, of: 4);

        ReasoningMonitorService.BudgetConcern(new SpendSnapshot(8, 10, "task"), plan)
            .Should().Be("Budget concern: 1/4 steps, task budget 80% used ($8.00 of $10.00) at 25% progress");
        ReasoningMonitorService.BudgetConcern(new SpendSnapshot(7, 10, "task"), plan).Should().BeNull();
    }

    [Fact]
    public void A_repeated_spend_concern_files_the_budget_fix_kind()
    {
        var plan = Plan(done: 1, of: 4);
        var concern = ReasoningMonitorService.BudgetConcern(new SpendSnapshot(8, 10, "task"), plan)!;
        plan.Escalations.Add(new EscalationAlert { Source = EscalationSource.ReasoningMonitor, Summary = concern });

        ReasoningMonitorService.RepeatedKind(plan, concern).Should().Be("monitor-budget");
    }
}
