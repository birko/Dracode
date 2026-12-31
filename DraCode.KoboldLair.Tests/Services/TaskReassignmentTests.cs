using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data;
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
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A task whose agent escalated that it is the wrong type goes to another agent type (TASK-258, FEATURE-032 D4): the
/// Kobold's suggestion, else Wyvern's choice, else <c>coding</c>, never a type it already ran as. The new agent starts on
/// a fresh plan, briefed on the earlier attempt. After two reassignments the next such escalation goes to a person, who
/// may answer with an agent type; with no type left the task fails.
/// </summary>
public class TaskReassignmentTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _workspace = null!;
    private KoboldFactory _kobolds = null!;
    private SqlPendingDecisionRepository _decisions = null!;
    private const string ProjectId = "proj-reassign";
    private const string ChartTask = "[ui-1] Draw the sales chart (src/chart.svg) from data/sales.csv";

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_reassign_{Guid.NewGuid():N}");
        _workspace = Path.Combine(_dir, "workspace");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        File.WriteAllText(Path.Combine(_dir, "specification.md"), "# Shop\n\nA sales chart.");
        var db = Path.Combine(_dir, "koboldlair.db");
        var projects = new SqlProjectRepository(db);
        await projects.InitializeAsync();
        _decisions = new SqlPendingDecisionRepository(db);
        await _decisions.InitializeAsync();
        _kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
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
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    /// <summary>Answers every call with one reply and records each request's text.</summary>
    private sealed class CannedProvider(string reply) : ILlmProvider
    {
        public List<string> Sent { get; } = new();
        public string Name => "canned";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Sent.Add(System.Text.Json.JsonSerializer.Serialize(messages));
            return Task.FromResult(new LlmResponse
            {
                StopReason = "end_turn",
                Content = new List<ContentBlock> { new() { Type = "text", Text = reply } }
            });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed record Setup(Drake Drake, TaskRecord Task, KoboldPlanService Plans, CannedProvider Wyvern);

    private Setup NewDrake(string wyvernReply = """{ "agentType": "python", "reason": "matplotlib draws charts" }""",
        string ranAs = "typescript", params string[] triedBefore)
    {
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "shop", OwnerId = "o", Paths = { Output = _dir } });
        var plans = new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
        var tracker = new TaskTracker();
        var task = tracker.AddTask(ChartTask);
        tracker.UpdateTask(task, TaskStatus.Working, ranAs);
        task.TriedAgentTypes.AddRange(triedBefore);
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", "ui-tasks.md"), "ollama", projectId: ProjectId,
            planService: plans, pendingDecisions: _decisions);
        var provider = new CannedProvider(wyvernReply);
        var options = new AgentOptions { WorkingDirectory = _dir, Verbose = false };
        drake.SetWyvern(new Wyvern("shop", Path.Combine(_dir, "specification.md"), new WyvernAgent(provider, options), "canned",
            new Dictionary<string, string>(), options, _dir));
        return new Setup(drake, task, plans, provider);
    }

    private async Task<(Kobold Kobold, CancellationTokenSource Run)> Running(Setup s)
    {
        var plan = new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = s.Task.Id, TaskDescription = ChartTask, Status = PlanStatus.InProgress, CurrentStepIndex = 1,
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "Parse sales.csv", Status = StepStatus.Completed, FilesToCreate = ["src/sales.ts"] },
                new ImplementationStep { Index = 2, Title = "Render the SVG", Status = StepStatus.InProgress, FilesToCreate = ["src/chart.svg"] },
            ]
        };
        await s.Plans.SavePlanAsync(plan);
        await s.Plans.SaveConversationCheckpointAsync(plan, [new Message { Role = "user", Content = "work" }]);
        var kobold = _kobolds.CreateKobold("ollama", s.Task.AssignedAgent!, new AgentOptions { WorkingDirectory = _workspace }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(s.Task.Id), s.Task.Task, ProjectId);
        kobold.ImplementationPlan = plan;
        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(kobold, KoboldStatus.Working);
        var run = new CancellationTokenSource();
        s.Drake.BeginRun(s.Task.Id, run);
        // A run stops when cancelled; an escalation does not wait for it here (TASK-269)
        s.Drake.RunStopWait = TimeSpan.Zero;
        run.Token.Register(() => s.Drake.EndRun(s.Task.Id, run));
        return (kobold, run);
    }

    private static EscalationAlert WrongType(Setup s, Kobold? kobold, string? suggested = null) => new()
    {
        Id = $"esc-{Guid.NewGuid():N}"[..12],
        ProjectId = ProjectId,
        TaskId = s.Task.Id,
        WorkerId = kobold?.Id.ToString(),
        AgentType = s.Task.AssignedAgent ?? "",
        Type = EscalationType.WrongAgentType,
        Summary = "Kobold requested escalation: drawing a chart needs a plotting library",
        SuggestedAgentType = suggested,
        ReflectionHistory = [new ReflectionEntry { Blockers = "no charting library in TypeScript's sandbox" }]
    };

    private static async Task<KoboldImplementationPlan?> Saved(Setup s)
    {
        await s.Plans.FlushPlanAsync(ProjectId, s.Task.Id);
        return await s.Plans.LoadPlanAsync(ProjectId, s.Task.Id);
    }

    [Fact]
    public async Task The_Kobolds_suggestion_takes_the_task_on_a_fresh_plan_briefed_on_the_earlier_attempt()
    {
        var s = NewDrake();
        var (kobold, run) = await Running(s);

        await s.Drake.HandleEscalationAsync(WrongType(s, kobold, suggested: "react"));

        s.Task.AssignedAgent.Should().Be("react");
        s.Task.TriedAgentTypes.Should().Equal("typescript");
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        run.IsCancellationRequested.Should().BeTrue("the run is stopped at once");
        s.Wyvern.Sent.Should().BeEmpty("the Kobold's own suggestion needs no model");

        var plan = (await Saved(s))!;
        plan.Status.Should().Be(PlanStatus.Failed, "the new agent plans afresh");
        var note = plan.ResolutionNotes.Should().ContainSingle().Subject.Text;
        note.Should().Contain("react agent").And.Contain("typescript agent").And.Contain("Parse sales.csv")
            .And.Contain("src/sales.ts").And.NotContain("src/chart.svg", "only finished steps' files")
            .And.Contain("no charting library in TypeScript's sandbox");
        (await s.Plans.LoadConversationCheckpointAsync(ProjectId, s.Task.Id)).Should().BeNull();
    }

    [Fact]
    public async Task The_stopped_runs_end_does_not_write_over_the_reassignment()
    {
        var s = NewDrake();
        var (kobold, _) = await Running(s);
        await s.Drake.HandleEscalationAsync(WrongType(s, kobold, suggested: "react"));

        await s.Drake.SyncTaskFromKoboldAsync(kobold);

        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        s.Task.AssignedAgent.Should().Be("react");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("typescript")]   // the type that escalated
    [InlineData("klingon")]      // no such type
    public async Task Without_a_usable_suggestion_Wyvern_chooses_from_the_types_not_yet_tried(string? suggested)
    {
        var s = NewDrake();
        var (kobold, _) = await Running(s);

        await s.Drake.HandleEscalationAsync(WrongType(s, kobold, suggested));

        s.Task.AssignedAgent.Should().Be("python");
        s.Wyvern.Sent.Should().ContainSingle().Which.Should().Contain("Already tried, never choose: typescript")
            .And.Contain("Draw the sales chart").And.Contain("no charting library");
    }

    [Theory]
    [InlineData("""{ "agentType": "typescript", "reason": "again" }""")]
    [InlineData("I don't know")]
    public async Task When_Wyvern_names_nothing_usable_the_general_coding_agent_takes_it(string reply)
    {
        var s = NewDrake(reply);
        var (kobold, _) = await Running(s);

        await s.Drake.HandleEscalationAsync(WrongType(s, kobold));

        s.Task.AssignedAgent.Should().Be("coding");
    }

    [Fact]
    public async Task With_every_choice_already_tried_the_task_fails_saying_which_types_ran()
    {
        var s = NewDrake("""{ "agentType": "typescript", "reason": "again" }""", ranAs: "coding", triedBefore: "typescript");
        var (kobold, run) = await Running(s);

        await s.Drake.HandleEscalationAsync(WrongType(s, kobold, suggested: "typescript"));

        s.Task.Status.Should().Be(TaskStatus.Failed);
        s.Task.ErrorMessage.Should().Contain("typescript, coding");
        DraCode.KoboldLair.Server.Jobs.FailureRecoveryJob.IsPermanent(s.Task).Should().BeTrue("another run cannot change it (TASK-393)");
        DraCode.KoboldLair.Server.Jobs.FailureRecoveryJob.GaveUpReason(s.Task, 5).Should().BeNull("its own fix task is filed");
        run.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task After_two_reassignments_the_next_goes_to_a_person_naming_the_types_tried()
    {
        var s = NewDrake(ranAs: "react", triedBefore: ["typescript", "javascript"]);
        var (kobold, _) = await Running(s);

        await s.Drake.HandleEscalationAsync(WrongType(s, kobold, suggested: "python"));

        s.Task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        s.Task.AssignedAgent.Should().Be("react", "nothing is reassigned before the person answers");
        var card = (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().ContainSingle().Subject;
        card.Question.Should().Contain("typescript, javascript, react").And.Contain("answer with the agent type");
    }

    [Fact]
    public async Task A_person_answering_with_an_agent_type_runs_the_task_as_that_type()
    {
        var s = NewDrake(ranAs: "react", triedBefore: ["typescript", "javascript"]);
        var (kobold, _) = await Running(s);
        await s.Drake.HandleEscalationAsync(WrongType(s, kobold));
        var card = (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Single();

        (await s.Drake.ResolvePendingDecisionAsync(card.Id, "python")).Should().Be(DecisionAnswerResult.Resolved);

        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        s.Task.AssignedAgent.Should().Be("python");
        s.Task.TriedAgentTypes.Should().Equal("typescript", "javascript", "react");
        (await Saved(s))!.ResolutionNotes.Should().Contain(n => n.Text.Contains("chosen by a person"));
    }

    [Fact]
    public async Task A_person_letting_it_be_handled_automatically_gets_a_new_type_without_a_second_card()
    {
        var s = NewDrake(ranAs: "react", triedBefore: ["typescript", "javascript"]);
        var (kobold, _) = await Running(s);
        await s.Drake.HandleEscalationAsync(WrongType(s, kobold));
        var card = (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Single();

        await s.Drake.ResolvePendingDecisionAsync(card.Id, PendingDecisionNotification.HandleAutomatically);

        s.Task.AssignedAgent.Should().Be("python", "Wyvern's choice");
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_person_answering_with_text_that_is_no_agent_type_keeps_the_type_as_before()
    {
        var s = NewDrake(ranAs: "react", triedBefore: ["typescript", "javascript"]);
        var (kobold, _) = await Running(s);
        await s.Drake.HandleEscalationAsync(WrongType(s, kobold));
        var card = (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Single();

        await s.Drake.ResolvePendingDecisionAsync(card.Id, "use a chart library you can import");

        s.Task.AssignedAgent.Should().Be("react");
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
    }

    // --- the reflect tool and storage -----------------------------------------------------------------

    [Fact]
    public async Task The_reflect_tool_carries_the_suggested_type_on_a_wrong_type_escalation_only()
    {
        var plan = new KoboldImplementationPlan { ProjectId = "p", TaskId = "t", Steps = [new ImplementationStep { Index = 1, Title = "s" }] };
        var alerts = new List<EscalationAlert>();
        var tool = new ReflectionTool(plan, null, null, "p", "t", Guid.NewGuid(), "typescript", alerts.Add, null);
        Dictionary<string, object> Escalate(string type) => new()
        {
            ["progress_percent"] = 10, ["confidence_percent"] = 10, ["decision"] = "escalate",
            ["escalation_type"] = type, ["blockers"] = "x", ["suggested_agent_type"] = "python"
        };

        await tool.ExecuteAsync("", Escalate("wrong_agent_type"));
        await tool.ExecuteAsync("", Escalate("needs_split"));

        alerts.Select(a => (a.Type, a.SuggestedAgentType)).Should().Equal(
            (EscalationType.WrongAgentType, "python"), (EscalationType.NeedsSplit, (string?)null));
    }

    [Fact]
    public void The_tried_types_survive_the_task_store()
    {
        var task = new TaskRecord { Id = Guid.NewGuid().ToString(), Task = ChartTask, TriedAgentTypes = ["typescript", "react"] };

        var back = EntityMapper.ToTaskRecord(EntityMapper.ToEntity(task, "ui"));

        back.TriedAgentTypes.Should().Equal("typescript", "react");
    }

    [Fact]
    public void The_spend_baseline_survives_the_task_store_on_create_and_update()
    {
        // TASK-027: a restart must not count a reshaped task's earlier spend again
        var task = new TaskRecord { Id = Guid.NewGuid().ToString(), Task = ChartTask, SpendBaselineUsd = 3.5 };
        var entity = EntityMapper.ToEntity(task, "ui");
        EntityMapper.ToTaskRecord(entity).SpendBaselineUsd.Should().Be(3.5);

        task.SpendBaselineUsd = 6.25;
        EntityMapper.UpdateEntity(entity, task, "ui");

        EntityMapper.ToTaskRecord(entity).SpendBaselineUsd.Should().Be(6.25);
    }

    [Fact]
    public async Task Another_agent_type_counts_the_tasks_spend_again_from_here()
    {
        // TASK-027: the new agent is measured by what it spends, not by the earlier type's spend
        var s = NewDrake();
        s.Drake.SpendReader = (_, _, baseline, _) => Task.FromResult<SpendSnapshot?>(new SpendSnapshot(4.25 - baseline, 10, "task"));
        var (kobold, _) = await Running(s);

        await s.Drake.HandleEscalationAsync(WrongType(s, kobold, suggested: "react"));

        s.Task.SpendBaselineUsd.Should().Be(4.25);
    }
}
