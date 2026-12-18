using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-320: a plan run resumed from its conversation checkpoint got the restored conversation, whose first message
/// carries the specification as it was when the task first ran, and a resume message that said nothing about a change.
/// The run's own check found none, since a resumed run is a new Kobold assigned the current text. So a task stopped
/// while the specification changed carried on against the old one. It is now told, with the current specification and
/// the constraints around it.
/// </summary>
public class ResumedSpecificationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_respec_{Guid.NewGuid():N}");
    private const string ProjectId = "proj-respec";
    private const string V1 = "# Todo app\n\nTasks are stored in a JSON file.";
    private const string V2 = "# Todo app\n\nTasks are stored in SQLite, never in a JSON file.";
    private const string Constraints = "⛔ PROJECT CONSTRAINTS\n- No network access at runtime";

    public ResumedSpecificationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class ScriptedProvider(Func<int, LlmResponse> script) : ILlmProvider
    {
        public List<List<Message>> Sent { get; } = [];
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Sent.Add([.. messages]);
            return Task.FromResult(script(Sent.Count));
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static LlmResponse Complete(int step) => new()
    {
        StopReason = "tool_use",
        Content =
        [
            new ContentBlock
            {
                Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = "update_plan_step",
                Input = new Dictionary<string, object> { ["step_index"] = step, ["status"] = "completed" }
            }
        ]
    };

    private static readonly LlmResponse Done = new()
    {
        StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Done." }]
    };

    private static string Context(string specification) => $"## Project Specification\n\n{specification}\n\n{Constraints}";

    private KoboldPlanService Plans()
    {
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "respec", OwnerId = "o", Paths = { Output = _dir } });
        return new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
    }

    /// <summary>
    /// A task stopped after step 1 with the given conversation saved, resumed now by a Kobold assigned
    /// <paramref name="specificationNow"/>. Returns what the first model call of the resumed run was sent.
    /// </summary>
    private async Task<List<Message>> Resume(string specificationNow, params Message[] saved)
    {
        var taskId = Guid.NewGuid();
        var plans = Plans();
        var plan = new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = taskId.ToString(), TaskDescription = "[store-1] Store the tasks",
            Status = PlanStatus.InProgress, CurrentStepIndex = 1,
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "model", Status = StepStatus.Completed },
                new ImplementationStep { Index = 2, Title = "store" },
            ]
        };
        await plans.SavePlanAsync(plan);
        await plans.SaveConversationCheckpointAsync(plan, [.. saved]);

        var provider = new ScriptedProvider(call => call == 1 ? Complete(2) : Done);
        var agent = new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(taskId, "[store-1] Store the tasks", ProjectId, Context(specificationNow),
            specificationText: specificationNow);
        kobold.ImplementationPlan = (await plans.LoadPlanAsync(ProjectId, taskId.ToString()))!;

        await kobold.StartWorkingWithPlanEnhancedAsync(plans, maxIterations: 6);

        provider.Sent.Should().NotBeEmpty();
        return provider.Sent[0];
    }

    private static Message User(string text) => new() { Role = "user", Content = text };
    private static Message Assistant(string text) => new() { Role = "assistant", Content = text };

    private static IEnumerable<string> UserTexts(List<Message> sent) => sent.Where(m => m.Role == "user").Select(m => m.GetText());

    [Fact]
    public async Task A_run_resumed_after_the_specification_changed_is_told_with_the_current_one_and_its_constraints()
    {
        var sent = await Resume(V2, User("Your task.\n\n" + Context(V1)), Assistant("Step 1 is done."));

        var resume = sent[^1].GetText();
        resume.Should().Contain("The project specification changed while this task was stopped");
        resume.Should().Contain(V2).And.Contain(Constraints, "the constraints block comes with it, intact");
        resume.Should().Contain("Continue from step 2", "the resume message itself still follows");
    }

    [Fact]
    public async Task A_run_resumed_with_the_specification_unchanged_is_told_nothing_new()
    {
        var sent = await Resume(V1, User("Your task.\n\n" + Context(V1)), Assistant("Step 1 is done."));

        UserTexts(sent).Should().NotContain(t => t.Contains("The project specification changed"));
    }

    [Fact]
    public async Task A_run_already_told_on_an_earlier_resume_is_not_told_again()
    {
        var sent = await Resume(V2,
            User("Your task.\n\n" + Context(V1)), Assistant("Step 1 is underway."),
            User("# The project specification changed while this task was stopped\n\n" + Context(V2)),
            Assistant("Step 1 is done, against the new specification."));

        UserTexts(sent).Count(t => t.Contains("The project specification changed")).Should().Be(1,
            "only the earlier resume's note, which the conversation already holds");
    }
}
