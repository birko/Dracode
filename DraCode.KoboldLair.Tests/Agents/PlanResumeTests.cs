using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-333 (CR-43): how a plan run picks up where an earlier one stopped is <see cref="PlanResume"/>'s, out of
/// <c>Kobold.cs</c>: which checkpoint it resumes, what it is told, what a stopped run saves, and when a checkpoint that
/// broke its resume is dropped. The run-level resume tests (<c>KoboldRunHooksTests</c>, <c>ResumedSpecificationTests</c>,
/// <c>ReopenedPlanTests</c>) still go through the whole run.
/// </summary>
public class PlanResumeTests : IDisposable
{
    private const string ProjectId = "proj-resume";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_resume_{Guid.NewGuid():N}");

    public PlanResumeTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private sealed class NoModel : ILlmProvider
    {
        public string Name => "none";
        public Action<string, string>? MessageCallback { get; set; }
        public Task<LlmResponse> SendMessageAsync(List<Message> m, List<Tool> t, string s, CancellationToken c = default) => throw new NotSupportedException();
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> m, List<Tool> t, string s, CancellationToken c = default) => throw new NotSupportedException();
    }

    private KoboldPlanService Plans()
    {
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "resume", OwnerId = "o", Paths = { Output = _dir } });
        return new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
    }

    private Kobold KoboldAt(int currentStep, Guid? taskId = null)
    {
        var id = taskId ?? Guid.NewGuid();
        var kobold = new Kobold(new CodingAgent(new NoModel(), new AgentOptions { WorkingDirectory = _dir, Verbose = false }), "coding");
        kobold.AssignTask(id, "[store-1] Store the tasks", ProjectId);
        kobold.ImplementationPlan = new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = id.ToString(), TaskDescription = "[store-1] Store the tasks",
            Status = PlanStatus.InProgress, CurrentStepIndex = currentStep,
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "model", Status = StepStatus.Completed },
                new ImplementationStep { Index = 2, Title = "store" },
            ]
        };
        return kobold;
    }

    private static Message User(string text) => new() { Role = "user", Content = text };

    private static HumanAnswer Answered(string id, string answer) =>
        new(id, PendingDecisionSource.AskHuman, "Which database?", null, null, answer, false, null);

    private static readonly TaskConversationCheckpoint AtStep1 = new() { StepIndex = 1, MessageCount = 1 };

    // --- what a resumed run is told -------------------------------------------------------------------------------

    [Fact]
    public void After_a_restart_it_is_told_the_server_restarted_and_where_to_go_on()
    {
        var (message, answers) = new PlanResume(KoboldAt(1), null).Message(AtStep1, [User("start")], resumeStepIndex: 1);

        message.Should().Contain("working on this task and finished step(s) 1. The server was restarted. Continue from step 2 of 2.",
            "step 2 is the one to do, not a finished one (TASK-391)");
        answers.Should().Be(0);
    }

    [Fact]
    public void Nothing_is_called_finished_when_no_step_is()
    {
        var kobold = KoboldAt(0);
        kobold.ImplementationPlan!.Steps[0].Status = StepStatus.InProgress;

        var (message, _) = new PlanResume(kobold, null).Message(new() { StepIndex = 0, MessageCount = 1 }, [User("start")], resumeStepIndex: 0);

        message.Should().StartWith("You were previously working on this task. The server was restarted.");
    }

    [Fact]
    public void An_answer_not_yet_heard_is_delivered_with_the_pause_and_one_already_heard_is_not()
    {
        var kobold = KoboldAt(1);
        kobold.HumanAnswers = [Answered("dec-1", "sqlite"), Answered("dec-2", "postgres")];
        var restored = new List<Message> { User("start"), User($"{HumanAnswer.TagFor("dec-1")} sqlite") };

        var (message, answers) = new PlanResume(kobold, null).Message(AtStep1, restored, resumeStepIndex: 1);

        answers.Should().Be(1);
        message.Should().Contain(HumanAnswer.TagFor("dec-2")).And.NotContain(HumanAnswer.TagFor("dec-1"));
        message.Should().Contain("Your task was paused for a person's decision. Continue from step 2 of 2.");
    }

    [Fact]
    public void An_answer_to_a_finished_plan_is_told_to_change_what_it_changes_and_finish()
    {
        var kobold = KoboldAt(2);
        kobold.HumanAnswers = [Answered("dec-1", "sqlite")];

        var (message, _) = new PlanResume(kobold, null).Message(AtStep1, [User("start")], resumeStepIndex: 2);

        message.Should().Contain("Every step of the plan is done.");
    }

    [Fact]
    public void A_revision_not_yet_heard_is_said_as_a_revision_not_a_restart()
    {
        var kobold = KoboldAt(1);
        kobold.ImplementationPlan!.ResolutionNotes.Add(new ResolutionNote
        {
            EscalationId = "esc-1", Text = $"{EscalationResolutionNote.TagFor("esc-1")} The plan now writes the store first."
        });

        var (message, _) = new PlanResume(kobold, null).Message(AtStep1, [User("start")], resumeStepIndex: 1);

        message.Should().StartWith(EscalationResolutionNote.TagFor("esc-1"));
        message.Should().Contain("Your plan was revised (see above). Continue from step 2 of 2: store.")
            .And.NotContain("The server was restarted");
    }

    [Fact]
    public void A_revision_already_heard_is_not_said_again()
    {
        var kobold = KoboldAt(1);
        var tag = EscalationResolutionNote.TagFor("esc-1");
        kobold.ImplementationPlan!.ResolutionNotes.Add(new ResolutionNote { EscalationId = "esc-1", Text = $"{tag} revised" });

        var (message, _) = new PlanResume(kobold, null).Message(AtStep1, [User("start"), User($"{tag} revised")], resumeStepIndex: 1);

        message.Should().NotContain(tag).And.Contain("The server was restarted");
    }

    // --- which checkpoint is resumed ------------------------------------------------------------------------------

    [Fact]
    public async Task A_plan_on_its_first_step_with_no_answer_resumes_nothing()
    {
        var plans = Plans();
        var kobold = KoboldAt(0);
        await plans.SavePlanAsync(kobold.ImplementationPlan!);
        await plans.SaveConversationCheckpointAsync(kobold.ImplementationPlan!, [User("start")]);

        (await new PlanResume(kobold, plans).LoadAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_plan_past_its_first_step_resumes_its_checkpoint()
    {
        var plans = Plans();
        var kobold = KoboldAt(1);
        await plans.SavePlanAsync(kobold.ImplementationPlan!);
        await plans.SaveConversationCheckpointAsync(kobold.ImplementationPlan!, [User("start")]);

        (await new PlanResume(kobold, plans).LoadAsync()).Should().NotBeNull();
    }

    [Fact]
    public async Task A_batch_resumes_only_a_checkpoint_of_the_same_steps()
    {
        var plans = Plans();
        var kobold = KoboldAt(1);
        kobold.ImplementationPlan!.BatchSteps = [0];
        await plans.SavePlanAsync(kobold.ImplementationPlan!);
        await plans.SaveConversationCheckpointAsync(kobold.ImplementationPlan!, [User("start")]);
        kobold.ImplementationPlan!.BatchSteps = [1];

        (await new PlanResume(kobold, plans).LoadAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_checkpoint_past_the_plans_end_is_deleted()
    {
        var plans = Plans();
        var kobold = KoboldAt(5);
        await plans.SavePlanAsync(kobold.ImplementationPlan!);
        await plans.SaveConversationCheckpointAsync(kobold.ImplementationPlan!, [User("start")]);
        kobold.ImplementationPlan!.CurrentStepIndex = 1;

        (await new PlanResume(kobold, plans).LoadAsync()).Should().BeNull();
        (await plans.LoadConversationCheckpointAsync(ProjectId, kobold.TaskId!.Value.ToString())).Should().BeNull();
    }

    // --- a checkpoint that broke its resume -------------------------------------------------------------------------

    [Theory]
    [InlineData(AgentRunOutcome.LlmFailed, 1, true)]
    [InlineData(AgentRunOutcome.NotConfigured, 1, true)]
    [InlineData(AgentRunOutcome.LlmFailed, 2, false)]
    [InlineData(AgentRunOutcome.Completed, 1, false)]
    public async Task A_failed_model_call_on_resume_with_no_step_done_drops_the_checkpoint(
        AgentRunOutcome outcome, int stepNow, bool dropped)
    {
        var plans = Plans();
        var kobold = KoboldAt(1);
        await plans.SavePlanAsync(kobold.ImplementationPlan!);
        await plans.SaveConversationCheckpointAsync(kobold.ImplementationPlan!, [User("start")]);
        var resume = new PlanResume(kobold, plans);
        var checkpoint = await resume.LoadAsync();

        (await resume.DropIfItBrokeTheResumeAsync(outcome, checkpoint, stepNow, resumeStepIndex: 1)).Should().Be(dropped);

        var left = await plans.LoadConversationCheckpointAsync(ProjectId, kobold.TaskId!.Value.ToString());
        (left == null).Should().Be(dropped);
    }

    // --- what a stopped run saves -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_stopped_run_saves_its_plan_and_conversation()
    {
        var plans = Plans();
        var kobold = KoboldAt(1);
        await plans.SavePlanAsync(kobold.ImplementationPlan!);

        await new PlanResume(kobold, plans).SaveOnStopAsync([User("start"), User("more")]);

        var saved = await plans.LoadConversationCheckpointAsync(ProjectId, kobold.TaskId!.Value.ToString());
        saved!.MessageCount.Should().Be(2);
        kobold.ImplementationPlan!.ExecutionLog.Should().Contain(e => e.Message.Contains("Graceful shutdown at step 2"));
    }

    [Fact]
    public async Task A_batch_that_did_not_ask_saves_no_conversation()
    {
        var plans = Plans();
        var kobold = KoboldAt(1);
        kobold.ImplementationPlan!.BatchSteps = [1];
        await plans.SavePlanAsync(kobold.ImplementationPlan!);

        await new PlanResume(kobold, plans).SaveOnStopAsync([User("start")]);

        (await plans.LoadConversationCheckpointAsync(ProjectId, kobold.TaskId!.Value.ToString())).Should().BeNull();
    }
}
