using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Orchestrators;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-309 (CR-41): Wyvern returns a project's whole task breakdown as one JSON reply. A reply cut at the model's
/// output limit was read as invalid JSON and sent for the one repair (TASK-265), which asked the same model to write the
/// same oversized content again. A cut reply (stop reason <c>max_tokens</c>) now fails as
/// <see cref="AnalysisCutException"/> and is never sent for repair; a cut repair fails the same way. TASK-329 answers
/// the cut with an analysis in parts (<c>WyvernAnalysisInPartsTests</c>).
/// </summary>
public class WyvernCutReplyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_wyvern_cut_{Guid.NewGuid():N}");

    public WyvernCutReplyTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "specification.md"), "# Shop\n\nUsers sign in with email.");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private const string HalfAnAnalysis = """{ "projectName": "Shop", "areas": [ { "name": "Backend", "tasks": [ { "id": "backend-1", "name": "Sign""";

    /// <summary>Answers each call from a script; counts the calls.</summary>
    private sealed class Scripted(params LlmResponse[] replies) : ILlmProvider
    {
        public int Calls { get; private set; }
        public List<string> Prompts { get; } = [];
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Prompts.Add(messages.Last(m => m.Role == "user").Content?.ToString() ?? "");
            return Task.FromResult(replies[Math.Min(Calls++, replies.Length - 1)]);
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static LlmResponse Reply(string text, string stopReason) =>
        new() { StopReason = stopReason, Content = [new ContentBlock { Type = "text", Text = text }] };

    private AgentOptions Options => new() { WorkingDirectory = _dir, Verbose = false };

    private Wyvern WyvernOn(ILlmProvider provider) =>
        new("shop", Path.Combine(_dir, "specification.md"), new WyvernAgent(provider, Options), "scripted",
            new Dictionary<string, string>(), Options, _dir);

    [Fact]
    public async Task A_cut_analysis_fails_as_cut()
    {
        var act = () => new WyvernAgent(new Scripted(Reply(HalfAnAnalysis, "max_tokens")), Options)
            .AnalyzeSpecificationAsync("# Shop");

        var thrown = await act.Should().ThrowAsync<AnalysisCutException>();
        thrown.Which.CharactersReceived.Should().Be(HalfAnAnalysis.Length);
        thrown.Which.Message.Should().Contain("output limit");
    }

    [Fact]
    public async Task A_cut_analysis_is_never_sent_for_repair()
    {
        // The next reply is the outline of an analysis in parts (TASK-329), here one naming no areas
        var provider = new Scripted(Reply(HalfAnAnalysis, "max_tokens"), Reply("""{ "projectName": "Shop", "areas": [] }""", "end_turn"));

        var act = () => WyvernOn(provider).AnalyzeProjectAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*outline*named no areas*");
        provider.Prompts.Should().NotContain(p => p.Contains("is not valid JSON"),
            "a repair would ask the same model for the same oversized content");
    }

    private const string Analysis = """{ "projectName": "Shop", "areas": [ { "name": "Backend", "tasks": [ { "id": "backend-1", "name": "Sign in", "description": "Create src/auth.ts with login(email)", "agentType": "typescript", "complexity": "low", "dependencies": [], "priority": "high" } ] } ], "totalTasks": 1 }""";

    [Fact]
    public async Task Invalid_JSON_that_is_not_cut_is_still_repaired_once()
    {
        var provider = new Scripted(
            Reply(Analysis + ",", "end_turn"),
            Reply(Analysis, "end_turn"));

        var analysis = await WyvernOn(provider).AnalyzeProjectAsync();

        provider.Calls.Should().Be(2, "TASK-265's repair still answers a reply that ended and does not parse");
        analysis.ProjectName.Should().Be("Shop");
    }

    [Fact]
    public async Task A_cut_repair_fails_as_cut()
    {
        var act = () => new WyvernAgent(new Scripted(Reply(HalfAnAnalysis, "max_tokens")), Options)
            .RepairJsonAsync("{ \"projectName\": \"Shop\", }", "trailing comma");

        await act.Should().ThrowAsync<AnalysisCutException>();
    }
}
