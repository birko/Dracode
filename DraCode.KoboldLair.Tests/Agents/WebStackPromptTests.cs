using System.Reflection;
using System.Text;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-305 (CR-37): Wyvern, the Kobold planner and the Kobold gave every project a web project's file rules
/// ("JavaScript → js/", "CSS → css/"), and Wyvern's JSON example for <c>structure</c> was a web layout, which an analysis
/// of a .NET project could copy. The web rules now reach only a web project (Wyrm's recommendation) or a web task (its
/// agent type), and the example shows the shape with placeholder keys.
/// </summary>
public class WebStackPromptTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_webstack_{Guid.NewGuid():N}");

    public WebStackPromptTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "specification.md"), "# Ledger\n\nRecord payments.");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private const string JsRule = "JavaScript/TypeScript files → `js/`";

    private const string Analysis = """{ "projectName": "Ledger", "areas": [ { "name": "Backend", "tasks": [ { "id": "backend-1", "name": "Payments", "description": "Create src/Payments.cs with Record(amount)", "agentType": "csharp", "complexity": "low", "dependencies": [], "priority": "high" } ] } ], "totalTasks": 1 }""";

    /// <summary>Records the system prompt and the first user message; answers with an analysis.</summary>
    private sealed class Recording : ILlmProvider
    {
        public string? SystemPrompt { get; private set; }
        public string? UserMessage { get; private set; }
        public List<string> UserMessages { get; } = [];
        public string Name => "recording";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            SystemPrompt ??= systemPrompt;
            UserMessage ??= messages.First(m => m.Role == "user").Content?.ToString();
            UserMessages.Add(messages.First(m => m.Role == "user").Content?.ToString() ?? "");
            return Task.FromResult(new LlmResponse
            {
                StopReason = "end_turn",
                Content = [new ContentBlock { Type = "text", Text = Analysis }],
            });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private AgentOptions Options => new() { WorkingDirectory = _dir, Verbose = false };

    private static string SystemPromptOf(Agent agent) =>
        (string)typeof(Agent).GetProperty("SystemPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(agent)!;

    private static WyrmRecommendation Recommendation(string[] languages, string[] stack, params (string Area, string Type)[] types) => new()
    {
        AnalysisSummary = "A ledger",
        RecommendedLanguages = [.. languages],
        TechnicalStack = [.. stack],
        RecommendedAgentTypes = types.ToDictionary(t => t.Area, t => t.Type),
    };

    // ── Which projects and tasks are web ones ──

    [Fact]
    public void A_recommendation_names_a_web_stack_by_language_stack_or_agent_type()
    {
        WebStack.Names(Recommendation(["C#"], ["ASP.NET Core", "Entity Framework"], ("backend", "csharp"))).Should().BeFalse();
        WebStack.Names(Recommendation(["Python"], ["FastAPI", "Node.js tooling"])).Should().BeFalse();
        WebStack.Names(null).Should().BeFalse("no recommendation names no stack");

        WebStack.Names(Recommendation(["C#", "TypeScript"], [])).Should().BeTrue();
        WebStack.Names(Recommendation(["C#"], ["ASP.NET Core with a React frontend"])).Should().BeTrue();
        WebStack.Names(Recommendation([], ["Vue.js 3"])).Should().BeTrue();
        WebStack.Names(Recommendation([], ["HTML/CSS"])).Should().BeTrue();
        WebStack.Names(Recommendation(["C#"], [], ("ui", "angular"))).Should().BeTrue();
    }

    [Theory]
    [InlineData("javascript", true)]
    [InlineData("React", true)]
    [InlineData("css", true)]
    [InlineData("csharp", false)]
    [InlineData("python", false)]
    [InlineData("coding", false)]
    [InlineData("", false)]
    public void A_task_is_a_web_one_by_its_agent_type(string agentType, bool web) =>
        WebStack.IsWebAgentType(agentType).Should().Be(web);

    // ── Wyvern ──

    [Fact]
    public void Wyverns_system_prompt_names_no_web_folders()
    {
        var prompt = SystemPromptOf(new WyvernAgent(new Recording(), Options));

        prompt.Should().NotContain("js/").And.NotContain("css/");
    }

    [Fact]
    public async Task Wyverns_analysis_of_a_csharp_project_gets_no_web_rules_and_a_neutral_example()
    {
        var provider = new Recording();

        await new WyvernAgent(provider, Options).AnalyzeSpecificationAsync("# Ledger", webProject: false);

        provider.UserMessage.Should().NotContain(JsRule).And.NotContain("\"js/\"").And.NotContain("\"css/\"")
            .And.NotContain("js-files");
        provider.UserMessage.Should().Contain("\"<folder>/\": \"<what it holds>\"")
            .And.Contain("`structure` describes THIS project's stack");
    }

    [Fact]
    public async Task Wyverns_analysis_of_a_web_project_gets_the_web_rules()
    {
        var provider = new Recording();

        await new WyvernAgent(provider, Options).AnalyzeSpecificationAsync("# Shop", webProject: true);

        foreach (var rule in WebStack.FileRules) provider.UserMessage.Should().Contain(rule);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wyvern_decides_from_Wyrms_recommendation(bool web)
    {
        var provider = new Recording();
        var wyvern = new Wyvern("ledger", Path.Combine(_dir, "specification.md"), new WyvernAgent(provider, Options), "recording",
            new Dictionary<string, string>(), Options, _dir);
        var recommendation = web
            ? Recommendation(["TypeScript"], ["React"], ("frontend", "react"))
            : Recommendation(["C#"], ["ASP.NET Core"], ("backend", "csharp"));

        await wyvern.AnalyzeProjectAsync(wyrmRecommendation: recommendation);

        provider.UserMessage!.Contains(JsRule).Should().Be(web);
        if (!web)
        {
            provider.UserMessages.Should().HaveCountGreaterThan(1, "the project's structure is asked for after the analysis");
            provider.UserMessages.Should().NotContain(m => m.Contains("js-modules") || m.Contains(JsRule));
        }
    }

    // ── The planner ──

    [Fact]
    public void The_planners_system_prompt_names_no_web_folders()
    {
        var prompt = SystemPromptOf(new KoboldPlannerAgent(new Recording(), Options));

        prompt.Should().NotContain("js/").And.NotContain("css/").And.NotContain("Web Project");
    }

    [Theory]
    [InlineData("csharp", false)]
    [InlineData("coding", false)]
    [InlineData("typescript", true)]
    public void The_planners_default_rules_are_a_web_projects_only_for_a_web_task(string agentType, bool web)
    {
        var prompt = new KoboldPlannerAgent(new Recording(), Options).BuildPlanningPrompt(
            "Record payments", null, null, null, null, null, null, null, null, agentType: agentType);

        prompt.Contains(JsRule).Should().Be(web);
        prompt.Contains("Source code → `src/` folder").Should().Be(!web);
    }

    // ── The Kobold ──

    private static string KoboldRules(ProjectStructure? structure, string agentType)
    {
        var sb = new StringBuilder();
        KoboldPromptBuilder.AppendFileLocationGuidelines(sb, structure, agentType);
        return sb.ToString();
    }

    private static ProjectStructure Structure() => new()
    {
        DirectoryPurposes = new() { ["src/"] = "Source" },
        FileLocationGuidelines = new() { ["class"] = "src/" },
    };

    [Theory]
    [InlineData("csharp", false)]
    [InlineData("python", false)]
    [InlineData("react", true)]
    public void A_kobolds_default_rules_are_a_web_projects_only_for_a_web_task(string agentType, bool web)
    {
        var rules = KoboldRules(null, agentType);

        rules.Contains(JsRule).Should().Be(web);
        rules.Contains("Source code → `src/` folder").Should().Be(!web);
    }

    /// <summary>
    /// TASK-330 (CR-38): every Kobold's execution rules told it to keep `.js` / `.ts` import extensions consistent, a C#,
    /// Python or PHP task included. The line is a web task's only.
    /// </summary>
    [Theory]
    [InlineData("typescript", true)]
    [InlineData("javascript", true)]
    [InlineData("csharp", false)]
    [InlineData("python", false)]
    public void The_import_extension_rule_is_a_web_tasks_only(string agentType, bool web)
    {
        var sb = new StringBuilder();
        KoboldPromptBuilder.AppendExecutionRules(sb, agentType);
        var rules = sb.ToString();

        rules.Contains("all `.js` or all `.ts`").Should().Be(web);
        rules.Should().Contain("use the ACTUAL exported names", "the rest of the import rules reach every task");
    }

    [Theory]
    [InlineData("csharp", false)]
    [InlineData("javascript", true)]
    public void With_wyverns_structure_the_never_in_root_line_is_a_web_tasks_only(string agentType, bool web)
    {
        var rules = KoboldRules(Structure(), agentType);

        rules.Should().Contain("class files → `src/`");
        rules.Contains("must **NEVER** be placed in the root folder").Should().Be(web);
    }
}
