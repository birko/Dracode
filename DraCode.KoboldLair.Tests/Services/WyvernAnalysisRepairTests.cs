using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Wyvern's analysis and a reply that is not valid JSON (TASK-265). A specification line holding quotes, copied unescaped
/// into a string, broke whole analyses and failed the project at once. Such a reply is now asked to be repaired once,
/// with the parser's error; only a repair that still is not valid JSON fails the analysis.
/// </summary>
public class WyvernAnalysisRepairTests : IAsyncLifetime
{
    private const string Plan =
        "{\"projectName\":\"p\",\"structure\":{\"architectureNotes\":\"one script\"}," +
        "\"constraints\":[\"Call reflect with decision \\\"continue\\\" first\"]," +
        "\"areas\":[{\"name\":\"cli\",\"tasks\":[{\"id\":\"cli-1\",\"name\":\"greet\",\"description\":\"Write greet.py\",\"agentType\":\"python\"}]}]}";

    // The same, with the quotes copied as they stand in the specification
    private const string Broken =
        "{\"projectName\":\"p\",\"structure\":{\"architectureNotes\":\"one script\"}," +
        "\"constraints\":[\"Call reflect with decision \"continue\" first\"]," +
        "\"areas\":[{\"name\":\"cli\",\"tasks\":[{\"id\":\"cli-1\",\"name\":\"greet\",\"description\":\"Write greet.py\",\"agentType\":\"python\"}]}]}";

    private const string Lookup = "LOOKUP";

    private string _dir = null!;
    private string _project = null!;
    private readonly ScriptedProvider _model = new();

    private sealed class ScriptedProvider : ILlmProvider
    {
        public readonly Queue<string> Replies = new();
        public readonly List<string> Prompts = new();
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Prompts.Add(messages[0].GetText());
            var reply = Replies.Dequeue();
            // "LOOKUP" stands for a read_file call before the answer
            return Task.FromResult(reply == Lookup
                ? new LlmResponse
                {
                    StopReason = "tool_use",
                    Content = new List<ContentBlock> { new() { Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = "read_file",
                        Input = new Dictionary<string, object> { ["file_path"] = "specification.md" } } }
                }
                : new LlmResponse
                {
                    StopReason = "end_turn",
                    Content = new List<ContentBlock> { new() { Type = "text", Text = reply } }
                });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    public Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_repair_{Guid.NewGuid():N}");
        _project = Path.Combine(_dir, "p");
        Directory.CreateDirectory(Path.Combine(_project, "workspace"));
        File.WriteAllText(Path.Combine(_project, "specification.md"), "# p\n\nCall reflect with decision \"continue\" first.");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private async Task<Wyvern> NewWyvern()
    {
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Providers = new() { new ProviderConfig { Name = "ollama", Type = "ollama", DefaultModel = "m", IsEnabled = true,
                RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new() } }
        };
        var repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await repo.InitializeAsync();
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        return new WyvernFactory(providers, repo, config) { AnalyzerProviderOverride = () => _model }
            .CreateWyvern("p", Path.Combine(_project, "specification.md"), _project);
    }

    [Fact]
    public void The_broken_reply_really_is_invalid_and_the_plan_valid()
    {
        FluentActions.Invoking(() => System.Text.Json.JsonDocument.Parse(Broken)).Should().Throw<System.Text.Json.JsonException>();
        FluentActions.Invoking(() => System.Text.Json.JsonDocument.Parse(Plan)).Should().NotThrow();
    }

    [Fact]
    public async Task A_reply_with_unescaped_quotes_is_repaired_once_and_analysed()
    {
        var wyvern = await NewWyvern();
        _model.Replies.Enqueue(Broken);
        _model.Replies.Enqueue(Plan);

        var analysis = await wyvern.AnalyzeProjectAsync();

        analysis.Areas.Should().ContainSingle().Which.Tasks.Should().ContainSingle();
        analysis.Constraints.Should().Contain("Call reflect with decision \"continue\" first");
        _model.Prompts.Should().HaveCount(2);
        _model.Prompts[1].Should().Contain("not valid JSON").And.Contain("The parser says:").And.Contain("is invalid after a value")
            .And.Contain(Broken).And.Contain("must be written \\\"");
    }

    [Fact]
    public async Task A_repair_may_look_the_specification_up_first()
    {
        var wyvern = await NewWyvern();
        _model.Replies.Enqueue(Broken);
        _model.Replies.Enqueue(Lookup);
        _model.Replies.Enqueue(Plan);

        var analysis = await wyvern.AnalyzeProjectAsync();

        analysis.Areas.Should().ContainSingle();
    }

    [Fact]
    public async Task A_valid_reply_makes_no_repair_call()
    {
        var wyvern = await NewWyvern();
        _model.Replies.Enqueue(Plan);

        await wyvern.AnalyzeProjectAsync();

        _model.Prompts.Should().ContainSingle();
    }

    [Fact]
    public async Task A_repair_that_is_still_broken_fails_the_analysis_after_one_try()
    {
        var wyvern = await NewWyvern();
        _model.Replies.Enqueue(Broken);
        _model.Replies.Enqueue(Broken);

        var act = () => wyvern.AnalyzeProjectAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("Failed to parse Wyvern analysis JSON*");
        _model.Prompts.Should().HaveCount(2, "asked to repair once, never more");
    }

    [Fact]
    public async Task A_repair_holding_no_JSON_fails_the_analysis_with_the_first_error()
    {
        var wyvern = await NewWyvern();
        _model.Replies.Enqueue(Broken);
        _model.Replies.Enqueue("Sorry, I cannot.");

        var act = () => wyvern.AnalyzeProjectAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Failed to parse Wyvern analysis JSON*is invalid after a value*");
    }

    [Fact]
    public async Task The_analysis_prompt_says_how_to_write_a_quote()
    {
        var wyvern = await NewWyvern();
        _model.Replies.Enqueue(Plan);

        await wyvern.AnalyzeProjectAsync();

        _model.Prompts[0].Should().Contain("Inside a string, write a double quote as \\\"");
    }
}
