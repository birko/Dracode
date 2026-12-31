using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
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
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The escalation loop closed for a plan revision (TASK-026, FEATURE-032 D1, D2, D6): when Drake revises a plan on a
/// WrongApproach escalation it writes a resolution note (what was kept, the steps now, what not to retry), stores it on
/// the plan and hands it to a Kobold still running, which hears it before its next model call; a later run hears it in
/// its first prompt, or once on resume. With <c>Planning:ResolutionFeedback</c> off no note is written.
/// </summary>
public class EscalationResolutionFeedbackTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _workspace = null!;
    private KoboldFactory _kobolds = null!;
    private const string ProjectId = "proj-resolve";
    private const string AuthTask = "[api-1] Create authentication service (src/services/AuthService.ts)";

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_resolve_{Guid.NewGuid():N}");
        _workspace = Path.Combine(_dir, "workspace");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        var projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await projects.InitializeAsync();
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

    // --- the note ---------------------------------------------------------------------------------

    private static EscalationAlert Alert(string? workerId = null, string? taskId = null) => new()
    {
        Id = "esc-1234-abcd",
        ProjectId = ProjectId,
        TaskId = taskId,
        WorkerId = workerId,
        Type = EscalationType.WrongApproach,
        Summary = "Kobold requested escalation: the REST client cannot reach the auth API",
        ReflectionHistory =
        [
            new ReflectionEntry { Iteration = 3, Blockers = "fetch() is blocked by CORS" },
            new ReflectionEntry { Iteration = 6, Blockers = "the REST client cannot reach the auth API from the browser" },
        ]
    };

    private static KoboldImplementationPlan Revised() => new()
    {
        CurrentStepIndex = 1,
        Steps =
        [
            new ImplementationStep { Index = 1, Title = "Write AuthService with login", Status = StepStatus.Completed },
            new ImplementationStep { Index = 2, Title = "Add refresh(token) through the server proxy", Status = StepStatus.Pending },
            new ImplementationStep { Index = 3, Title = "Test the proxy route", Status = StepStatus.Pending },
        ]
    };

    [Fact]
    public void The_note_names_the_escalation_what_was_kept_the_steps_now_and_what_not_to_retry()
    {
        var note = EscalationResolutionNote.ForRevision(Alert(), Revised());

        note.EscalationId.Should().Be("esc-1234-abcd");
        note.Text.Should().StartWith(EscalationResolutionNote.TagFor("esc-1234-abcd"))
            .And.Contain("WrongApproach")
            .And.Contain("revising your plan")
            .And.Contain("step 1 (Write AuthService with login)")
            .And.Contain("2. Add refresh(token) through the server proxy")
            .And.Contain("3. Test the proxy route")
            .And.Contain("Do not retry")
            .And.Contain("the REST client cannot reach the auth API from the browser", "the latest blocker is what not to retry");
    }

    [Fact]
    public void Without_a_blocker_the_note_says_not_to_retry_what_the_escalation_named()
    {
        var alert = Alert();
        alert.ReflectionHistory = [];

        EscalationResolutionNote.ForRevision(alert, Revised()).Text
            .Should().Contain("Do not retry").And.Contain("the REST client cannot reach the auth API");
    }

    [Fact]
    public void A_skipped_step_is_kept_and_a_failed_one_is_still_to_do()
    {
        var plan = Revised();
        plan.Steps[1].Status = StepStatus.Skipped;
        plan.Steps[2].Status = StepStatus.Failed;

        var text = EscalationResolutionNote.ForRevision(Alert(), plan).Text;

        text.Should().Contain("step 2 (Add refresh(token) through the server proxy)").And.Contain("3. Test the proxy route");
    }

    [Fact]
    public void A_revision_with_nothing_kept_says_so()
    {
        var plan = Revised();
        plan.Steps[0].Status = StepStatus.Pending;

        EscalationResolutionNote.ForRevision(Alert(), plan).Text.Should().Contain("No step was kept").And.Contain("1. Write AuthService");
    }

    // --- Drake writes it ------------------------------------------------------------------------

    /// <summary>A planner that answers a revision with one new step.</summary>
    private sealed class RevisingProvider : ILlmProvider
    {
        private int _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Interlocked.Increment(ref _calls) == 1
                ? new LlmResponse
                {
                    StopReason = "tool_use",
                    Content = new List<ContentBlock>
                    {
                        new()
                        {
                            Type = "tool_use", Id = "p1", Name = "create_implementation_plan",
                            Input = new Dictionary<string, object>
                            {
                                ["steps"] = System.Text.Json.JsonDocument.Parse(
                                    """[{"title":"Add refresh(token) through the server proxy","description":"Avoid the browser call","files_to_modify":["src/services/AuthService.ts"]}]""").RootElement.Clone()
                            }
                        }
                    }
                }
                : new LlmResponse { StopReason = "end_turn", Content = new List<ContentBlock> { new() { Type = "text", Text = "revised" } } });

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private (Drake Drake, TaskRecord Task, KoboldPlanService Plans) NewDrake(bool feedback = true)
    {
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "resolve", OwnerId = "o", Paths = { Output = _dir } });
        var plans = new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
        var planner = new KoboldPlannerAgent(new RevisingProvider(), new AgentOptions { WorkingDirectory = _workspace, MaxIterations = 3 });
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", "backend-tasks.md"), "ollama",
            projectId: ProjectId, planService: plans, plannerAgent: planner) { ResolutionFeedback = feedback };
        var task = tracker.AddTask(AuthTask);
        tracker.UpdateTask(task, TaskStatus.Working, "csharp");
        return (drake, task, plans);
    }

    private static async Task<KoboldImplementationPlan> SavePlan(KoboldPlanService plans, TaskRecord task)
    {
        var plan = new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = task.Id, TaskDescription = AuthTask, Status = PlanStatus.InProgress, CurrentStepIndex = 1,
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "Write AuthService with login", Status = StepStatus.Completed },
                new ImplementationStep { Index = 2, Title = "Call the auth API with fetch()", Status = StepStatus.InProgress },
            ]
        };
        await plans.SavePlanAsync(plan);
        return plan;
    }

    /// <summary>The plan as stored, once Drake's debounced save has been written.</summary>
    private static async Task<KoboldImplementationPlan> Saved(KoboldPlanService plans, TaskRecord task)
    {
        await plans.FlushPlanAsync(ProjectId, task.Id);
        return (await plans.LoadPlanAsync(ProjectId, task.Id))!;
    }

    [Fact]
    public async Task A_revision_stores_the_note_on_the_plan_and_queues_it_for_the_Kobold_still_running()
    {
        var (drake, task, plans) = NewDrake();
        var plan = await SavePlan(plans, task);
        plan.CoherenceRevisedSteps.Add(2);
        var before = DateTime.UtcNow;
        var kobold = _kobolds.CreateKobold("ollama", "csharp", new AgentOptions { WorkingDirectory = _workspace }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, ProjectId);
        kobold.ImplementationPlan = plan;

        await drake.HandleEscalationAsync(Alert(kobold.Id.ToString(), task.Id));

        // The planner revised a copy: the live plan must know its steps were renumbered too (TASK-389)
        plan.RevisedAt.Should().NotBeNull().And.BeOnOrAfter(before);
        plan.CoherenceRevisedSteps.Should().BeEmpty("step 2 is another step now");
        var tag = EscalationResolutionNote.TagFor("esc-1234-abcd");
        var stored = await Saved(plans, task);
        stored.Steps.Select(s => s.Title).Should().Equal("Write AuthService with login", "Add refresh(token) through the server proxy");
        var note = stored.ResolutionNotes.Should().ContainSingle().Subject;
        note.Text.Should().StartWith(tag).And.Contain("2. Add refresh(token) through the server proxy").And.Contain("step 1 (Write AuthService with login)");
        kobold.QueuedResolutionNotes.Should().ContainSingle().Which.Should().Be(note.Text);
    }

    [Fact]
    public async Task A_revision_of_a_saved_plan_with_no_Kobold_running_stores_the_note_for_the_next_run()
    {
        var (drake, task, plans) = NewDrake();
        await SavePlan(plans, task);

        await drake.HandleEscalationAsync(Alert(Guid.NewGuid().ToString(), task.Id));

        (await Saved(plans, task)).ResolutionNotes.Should().ContainSingle()
            .Which.Text.Should().StartWith(EscalationResolutionNote.TagFor("esc-1234-abcd"));
    }

    [Fact]
    public async Task With_resolution_feedback_off_the_plan_is_revised_and_no_note_is_written_or_queued()
    {
        var (drake, task, plans) = NewDrake(feedback: false);
        var plan = await SavePlan(plans, task);
        var kobold = _kobolds.CreateKobold("ollama", "csharp", new AgentOptions { WorkingDirectory = _workspace }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, ProjectId);
        kobold.ImplementationPlan = plan;

        await drake.HandleEscalationAsync(Alert(kobold.Id.ToString(), task.Id));

        var stored = await Saved(plans, task);
        stored.Steps.Should().HaveCount(2).And.Contain(s => s.Title == "Add refresh(token) through the server proxy");
        stored.ResolutionNotes.Should().BeEmpty();
        kobold.QueuedResolutionNotes.Should().BeEmpty();
    }
}
