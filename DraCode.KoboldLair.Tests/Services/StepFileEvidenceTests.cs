using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-283 (CR-5): a plan step is completed only when its files show its work. Auto-advance used to complete the current
/// step whenever Birko's validators passed, and they only ask that a file to create exists: on a reopened or resumed task
/// the files are already there, so a read-only turn completed a step, and each later turn the next one. Now auto-advance
/// needs each named file written during the step and not empty, and <c>update_plan_step completed</c> is refused while a
/// named file is missing or empty.
/// </summary>
public class StepFileEvidenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_evidence_{Guid.NewGuid():N}");

    public StepFileEvidenceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Old(string file, string content = "def run():\n    pass\n")
    {
        var path = Path.Combine(_dir, file);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        return path;
    }

    private sealed class ScriptedProvider(Func<int, LlmResponse> script) : ILlmProvider
    {
        private int _calls;
        public int Calls => _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => Task.FromResult(script(++_calls));

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>Writes <c>path</c> with <c>content</c> (default: nothing), or only reads when no path is given.</summary>
    private sealed class WriteTool : Tool
    {
        public override string Name => "write";
        public override string Description => "test tool";
        public override object? InputSchema => new { type = "object" };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input,
            CancellationToken cancellationToken = default)
        {
            if (input.TryGetValue("path", out var path))
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, path.ToString()!),
                    input.TryGetValue("content", out var c) ? c.ToString() : "", cancellationToken);
            return "ok";
        }
    }

    private static LlmResponse Write(string? path = null, string? content = null)
    {
        var input = new Dictionary<string, object>();
        if (path != null) input["path"] = path;
        if (content != null) input["content"] = content;
        return new LlmResponse
        {
            StopReason = "tool_use",
            Content = [new ContentBlock { Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = "write", Input = input }]
        };
    }

    private static readonly LlmResponse EndTurn = new() { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "ok" }] };

    private Kobold KoboldWith(Func<int, LlmResponse> script, params ImplementationStep[] steps)
    {
        var agent = new CodingAgent(new ScriptedProvider(script), new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        agent.AddTool(new WriteTool());
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "rebuild the CLI");
        kobold.ImplementationPlan = new KoboldImplementationPlan { Steps = steps.ToList() };
        return kobold;
    }

    // --- auto-advance ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_reopened_task_whose_files_exist_has_no_step_completed_by_read_only_turns()
    {
        Old("store.py");
        Old("routes.py");
        var kobold = KoboldWith(call => call <= 4 ? Write() : EndTurn,
            new ImplementationStep { Index = 1, Title = "store", FilesToCreate = ["store.py"] },
            new ImplementationStep { Index = 2, Title = "routes", FilesToModify = ["routes.py"] });

        await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 10);

        kobold.ImplementationPlan!.Steps.Should().OnlyContain(s => s.Status != StepStatus.Completed,
            "files from an earlier run are no evidence of this run's work");
        kobold.Status.Should().NotBe(KoboldStatus.Done);
    }

    [Fact]
    public async Task A_file_written_empty_during_the_step_does_not_complete_it()
    {
        var kobold = KoboldWith(call => call == 1 ? Write("store.py") : EndTurn,
            new ImplementationStep { Index = 1, Title = "store", FilesToCreate = ["store.py"] });

        await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 10);

        File.Exists(Path.Combine(_dir, "store.py")).Should().BeTrue();
        kobold.ImplementationPlan!.Steps[0].Status.Should().NotBe(StepStatus.Completed);
    }

    [Fact]
    public async Task A_file_written_with_content_during_the_step_still_completes_it()
    {
        var kobold = KoboldWith(call => call == 1 ? Write("store.py", "class Store: pass") : EndTurn,
            new ImplementationStep { Index = 1, Title = "store", FilesToCreate = ["store.py"] });

        await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 10);

        var step = kobold.ImplementationPlan!.Steps[0];
        step.Status.Should().Be(StepStatus.Completed);
        step.Metrics.AutoCompleted.Should().BeTrue();
    }

    [Fact]
    public void A_step_never_started_cannot_show_its_files_were_written_for_it()
    {
        Old("store.py");
        var step = new ImplementationStep { Index = 1, FilesToCreate = ["store.py"] };

        StepFileEvidence.Problems(step, _dir, writtenThisRun: true).Should().ContainSingle()
            .Which.Should().Be("store.py was not written during this step");
        StepFileEvidence.Problems(step, _dir, writtenThisRun: false).Should().BeEmpty();
    }

    // --- update_plan_step ---------------------------------------------------------------------------------

    private (KoboldImplementationPlan Plan, UpdatePlanStepTool Tool) Tool(params string[] files)
    {
        var plan = new KoboldImplementationPlan
        {
            ProjectId = "p", TaskId = "t",
            Steps = [new ImplementationStep { Index = 1, Title = "store", FilesToCreate = files.ToList() },
                     new ImplementationStep { Index = 2, Title = "routes" }]
        };
        return (plan, new UpdatePlanStepTool(plan, null, projectId: "p", taskId: "t"));
    }

    private static Dictionary<string, object> Completed(int index) => new() { ["step_index"] = index, ["status"] = "completed" };

    [Fact]
    public async Task Completing_a_step_whose_file_is_missing_is_refused_naming_it()
    {
        var (plan, tool) = Tool("store.py", "models.py");
        Old("models.py");

        var reply = await tool.ExecuteAsync(_dir, Completed(1));

        reply.Should().StartWith("Error: Step 1 is not completed").And.Contain("store.py does not exist").And.NotContain("models.py");
        plan.Steps[0].Status.Should().NotBe(StepStatus.Completed);
        plan.CurrentStepIndex.Should().Be(0);
    }

    [Fact]
    public async Task Completing_a_step_whose_file_is_empty_is_refused_naming_it()
    {
        var (plan, tool) = Tool("store.py");
        Old("store.py", content: "  \n");

        var reply = await tool.ExecuteAsync(_dir, Completed(1));

        reply.Should().Contain("store.py is empty");
        plan.Steps[0].Status.Should().NotBe(StepStatus.Completed);
    }

    [Fact]
    public async Task Completing_a_step_whose_files_hold_something_is_accepted_even_from_an_earlier_run()
    {
        var (plan, tool) = Tool("store.py");
        Old("store.py");

        var reply = await tool.ExecuteAsync(_dir, Completed(1));

        reply.Should().NotStartWith("Error");
        plan.Steps[0].Status.Should().Be(StepStatus.Completed);
    }

    [Fact]
    public async Task A_step_with_no_files_is_completed_on_the_models_word()
    {
        var (plan, tool) = Tool("store.py");
        Old("store.py");

        await tool.ExecuteAsync(_dir, Completed(2));

        plan.Steps[1].Status.Should().Be(StepStatus.Completed);
    }
}
