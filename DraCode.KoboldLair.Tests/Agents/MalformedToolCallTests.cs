using System.Text.Json;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-294 (CR-25): a tool call whose arguments were not valid JSON failed the model's whole reply on the OpenAI-style
/// providers (a failed Kobold run), and ran the tool with no arguments or one <c>_raw</c> argument on Z.AI and the
/// streaming paths. Birko TASK-1107 makes every provider build the call through <see cref="ContentBlock.ToolUse(string?, string?, string?)"/>,
/// which marks it unparsed, and the agent answers it with the parser's error instead of running it. These run such a
/// reply through a Kobold, the way a task's run meets it: the run goes on, the reply's good call still runs, and the
/// model hears what failed to parse.
/// </summary>
public class MalformedToolCallTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_malformed_{Guid.NewGuid():N}");

    public MalformedToolCallTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // What a local model sends: the content's closing quote and brace are missing.
    private const string BrokenArguments = "{\"file_path\": \"broken.cs\", \"content\": \"class Broken {";

    /// <summary>
    /// Call 1: one broken write_file call beside a good one, built as a provider builds them. Then, on a plan run, the
    /// second step is marked; then the reply ends. Records what each call was sent.
    /// </summary>
    private sealed class BrokenCallProvider(bool withPlan) : ILlmProvider
    {
        public List<List<Message>> Calls { get; } = [];
        public string Name => "broken-call";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls.Add([.. messages]);
            var call = Calls.Count;
            if (call == 1)
                return Task.FromResult(new LlmResponse
                {
                    StopReason = "tool_use",
                    Content =
                    [
                        ContentBlock.ToolUse("bad", "write_file", BrokenArguments),
                        ContentBlock.ToolUse("good", "write_file", "{\"file_path\": \"store.cs\", \"content\": \"class Store {}\"}"),
                    ]
                });
            if (withPlan && call == 2)
                return Task.FromResult(new LlmResponse
                {
                    StopReason = "tool_use",
                    Content = [ContentBlock.ToolUse("step", "update_plan_step", "{\"step_index\": 2, \"status\": \"completed\"}")]
                });
            return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Done." }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private (Kobold Kobold, BrokenCallProvider Provider) KoboldOn(bool withPlan)
    {
        var provider = new BrokenCallProvider(withPlan);
        var kobold = new Kobold(new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false }), "coding");
        kobold.AssignTask(Guid.NewGuid(), "[api-1] write the store", "proj", "# Spec\n\nA store.");
        if (withPlan)
            kobold.ImplementationPlan = new KoboldImplementationPlan
            {
                Steps =
                [
                    new ImplementationStep { Index = 1, Title = "write the store", FilesToCreate = ["store.cs"] },
                    // A second step, so the run goes on to a call that carries the first reply's results
                    new ImplementationStep { Index = 2, Title = "review the store" },
                ]
            };
        return (kobold, provider);
    }

    // Tool results go back as the next user message, a list of { type, tool_use_id, content } objects.
    private static string ResultOf(BrokenCallProvider provider, string toolUseId)
    {
        provider.Calls.Should().HaveCountGreaterThan(1, "the model hears the tools' results on its next call");
        var results = JsonSerializer.SerializeToElement(provider.Calls[1].Last().Content);
        return results.EnumerateArray().Single(r => r.GetProperty("tool_use_id").GetString() == toolUseId)
            .GetProperty("content").GetString()!;
    }

    private void TheBrokenCallIsAnsweredAndTheGoodOneRuns(BrokenCallProvider provider)
    {
        var broken = ResultOf(provider, "bad");
        broken.Should().StartWith("Error: the arguments of this write_file call are not valid JSON")
            .And.Contain("the tool was not run")
            .And.Contain(BrokenArguments, "the model sees the arguments it sent");
        File.Exists(Path.Combine(_dir, "broken.cs")).Should().BeFalse("a call that did not parse is never run");

        ResultOf(provider, "good").Should().Be("OK");
        File.ReadAllText(Path.Combine(_dir, "store.cs")).Should().Be("class Store {}");
    }

    [Fact]
    public async Task A_run_survives_a_malformed_call_and_runs_the_replys_other_calls()
    {
        var (kobold, provider) = KoboldOn(withPlan: false);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 5);

        kobold.Status.Should().Be(KoboldStatus.Done, kobold.ErrorMessage);
        TheBrokenCallIsAnsweredAndTheGoodOneRuns(provider);
    }

    [Fact]
    public async Task A_plan_run_survives_a_malformed_call_and_finishes_its_step()
    {
        var (kobold, provider) = KoboldOn(withPlan: true);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        kobold.Status.Should().Be(KoboldStatus.Done, kobold.ErrorMessage);
        kobold.ImplementationPlan!.Steps.Should().OnlyContain(s => s.Status == StepStatus.Completed);
        TheBrokenCallIsAnsweredAndTheGoodOneRuns(provider);
    }
}
