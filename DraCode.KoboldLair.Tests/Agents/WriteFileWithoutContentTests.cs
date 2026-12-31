using System.Text.Json;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-318 (CR-5): Birko's <c>write_file</c> read a missing <c>content</c> as "", wrote an empty file and answered OK,
/// so a model that forgot the argument heard success and learned otherwise only at the step's check. Birko TASK-1100
/// refuses it; these run it through a Kobold, the way a task's run reaches the tool, so a KoboldLair tool set that
/// swapped in its own <c>write_file</c> would show here.
/// </summary>
public class WriteFileWithoutContentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_writefile_{Guid.NewGuid():N}");

    public WriteFileWithoutContentTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>Calls <c>write_file</c> with the given input first, then ends; records what each call was sent.</summary>
    private sealed class OneWriteProvider(Dictionary<string, object> input) : ILlmProvider
    {
        public List<List<Message>> Calls { get; } = [];
        public string Name => "one-write";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls.Add([.. messages]);
            return Task.FromResult(Calls.Count == 1
                ? new LlmResponse
                {
                    StopReason = "tool_use",
                    Content = [new ContentBlock { Type = "tool_use", Id = "w1", Name = "write_file", Input = input }]
                }
                : new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Done." }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private async Task<string> RunAsync(Dictionary<string, object> input)
    {
        var provider = new OneWriteProvider(input);
        var kobold = new Kobold(new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false }), "coding");
        kobold.AssignTask(Guid.NewGuid(), "[cli-1] add the export command", "proj", "# Spec\n\nExport tasks as CSV.");

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 3);

        provider.Calls.Should().HaveCountGreaterThan(1, "the model hears the tool's result on its next call");
        // Tool results go back as the next user message, a list of { type, tool_use_id, content } objects.
        var results = JsonSerializer.SerializeToElement(provider.Calls[1].Last().Content);
        return results.EnumerateArray().Single(r => r.GetProperty("tool_use_id").GetString() == "w1")
            .GetProperty("content").GetString()!;
    }

    [Fact]
    public async Task A_write_without_content_is_an_error_and_writes_nothing()
    {
        var result = await RunAsync(new Dictionary<string, object> { ["file_path"] = "export.cs" });

        result.Should().StartWith("Error: content is required");
        File.Exists(Path.Combine(_dir, "export.cs")).Should().BeFalse();
    }

    [Fact]
    public async Task An_explicit_empty_content_still_writes_an_empty_file()
    {
        var result = await RunAsync(new Dictionary<string, object> { ["file_path"] = "__init__.py", ["content"] = "" });

        result.Should().Be("OK");
        File.ReadAllText(Path.Combine(_dir, "__init__.py")).Should().BeEmpty();
    }
}
