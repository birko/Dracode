using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Orchestrators;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-329 (CR-41): Wyvern wrote a project's whole task breakdown as one reply, which on a provider with a small output
/// limit (vLLM, SGLang and llama.cpp send 8,192 tokens, about 15 tasks) is cut at a real project's size, and TASK-309
/// made that cut fail the analysis, every cycle. A cut analysis is now made in parts: an outline (structure, areas,
/// requirements), one reply per area given the tasks written before it, merged as one analysis with ids unique across the
/// areas, and one more reply for requirements no area covered. The project's later analyses start in parts.
/// </summary>
public class WyvernAnalysisInPartsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_wyvern_parts_{Guid.NewGuid():N}");

    public WyvernAnalysisInPartsTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "specification.md"), "# Shop\n\nUsers sign in, fill a cart and check out.");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>Answers each prompt by what it asks for, and records the prompts.</summary>
    private sealed class ByPrompt(Func<string, LlmResponse> answer) : ILlmProvider
    {
        public List<string> Prompts { get; } = [];
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            var prompt = messages.Last(m => m.Role == "user").Content?.ToString() ?? "";
            Prompts.Add(prompt);
            return Task.FromResult(answer(prompt));
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static LlmResponse Reply(string text, string stopReason = "end_turn") =>
        new() { StopReason = stopReason, Content = [new ContentBlock { Type = "text", Text = text }] };

    private const string Cut = """{ "projectName": "Shop", "areas": [ { "name": "Backend", "tasks": [ { "id": "backend-1", "name": "Sign""";

    private const string Outline = """
        { "projectName": "Shop", "constraints": ["No external payment SDK"], "outOfScope": ["Gift cards"],
          "structure": { "architectureNotes": "src/ by module" },
          "areas": [ { "name": "Backend", "scope": "the API: sign-in, cart, orders" }, { "name": "Frontend", "scope": "the pages" } ],
          "requirements": ["Sign in", "Cart", "Checkout"], "estimatedComplexity": "medium" }
        """;

    // Each area names a task "core-1": the second is renamed, and its own dependency on it follows
    private const string BackendTasks = """
        { "tasks": [
            { "id": "backend-1", "name": "Sign-in API", "description": "src/api/auth.ts", "agentType": "typescript", "priority": "high" },
            { "id": "core-1", "name": "Shared types", "description": "src/types.ts", "agentType": "typescript" } ],
          "requirementsCoverage": { "Sign in": "backend-1" } }
        """;

    private const string FrontendTasks = """
        { "tasks": [
            { "id": "core-1", "name": "Page shell", "description": "src/web/shell.ts", "agentType": "typescript" },
            { "id": "frontend-1", "name": "Cart page", "description": "src/web/cart.ts", "agentType": "typescript", "dependencies": ["backend-1", "core-1"] } ],
          "requirementsCoverage": { "cart": "frontend-1" } }
        """;

    private const string GapTasks = """
        { "areas": [ { "name": "Frontend", "tasks": [
            { "id": "frontend-2", "name": "Checkout page", "description": "src/web/checkout.ts", "agentType": "typescript", "dependencies": ["frontend-1"] } ] } ],
          "requirementsCoverage": { "Checkout": "frontend-2" } }
        """;

    private static LlmResponse Parts(string prompt, bool cutWhole = true) =>
        prompt.Contains("return your task breakdown as JSON") ? Reply(Cut, cutWhole ? "max_tokens" : "end_turn")
        : prompt.Contains("plan it WITHOUT tasks") ? Reply(Outline)
        : prompt.Contains("## YOUR AREA: Backend") ? Reply(BackendTasks)
        : prompt.Contains("## YOUR AREA: Frontend") ? Reply(FrontendTasks)
        : prompt.Contains("have no task yet") ? Reply(GapTasks)
        : throw new InvalidOperationException($"unexpected prompt: {prompt[..Math.Min(200, prompt.Length)]}");

    private AgentOptions Options => new() { WorkingDirectory = _dir, Verbose = false };

    private Wyvern WyvernOn(ILlmProvider provider) =>
        new("shop", Path.Combine(_dir, "specification.md"), new WyvernAgent(provider, Options), "scripted",
            new Dictionary<string, string>(), Options, _dir);

    [Fact]
    public async Task A_cut_analysis_is_made_in_parts_and_merged_as_one()
    {
        var provider = new ByPrompt(p => Parts(p));
        var wyvern = WyvernOn(provider);

        var analysis = await wyvern.AnalyzeProjectAsync();

        wyvern.AnalyzesInParts.Should().BeTrue();
        analysis.ProjectName.Should().Be("Shop");
        analysis.Constraints.Should().Contain("No external payment SDK");
        analysis.Areas.Select(a => a.Name).Should().Equal("Backend", "Frontend");
        var ids = analysis.Areas.SelectMany(a => a.Tasks).Select(t => t.Id).ToList();
        ids.Should().Equal("backend-1", "core-1", "core-1-2", "frontend-1", "frontend-2");
        ids.Should().OnlyHaveUniqueItems();
        analysis.TotalTasks.Should().Be(5);

        var cart = analysis.Areas[1].Tasks.Single(t => t.Id == "frontend-1");
        cart.Dependencies.Should().Equal(["backend-1", "core-1-2"], "another area's task stays a dependency; its own renamed one follows the rename");

        provider.Prompts.Single(p => p.Contains("## YOUR AREA: Frontend")).Should().Contain("[backend-1] Sign-in API (Backend)",
            "a later area is told the tasks written before it");
    }

    [Fact]
    public async Task A_requirement_no_area_covered_gets_its_tasks_and_the_coverage_is_the_wholes()
    {
        var provider = new ByPrompt(p => Parts(p));

        var analysis = await WyvernOn(provider).AnalyzeProjectAsync();

        var gap = provider.Prompts.Single(p => p.Contains("have no task yet"));
        var asked = gap[gap.IndexOf("no task yet:", StringComparison.Ordinal)..gap.IndexOf("Write the tasks", StringComparison.Ordinal)];
        asked.Should().Contain("- Checkout")
            .And.NotContain("- Sign in", "a requirement an area covered is not asked again")
            .And.NotContain("- Cart", "coverage is matched by name whatever its case");
        analysis.RequirementsCoverage.Keys.Should().BeEquivalentTo(["Sign in", "cart", "Checkout"]);
        analysis.Areas[1].Tasks.Should().Contain(t => t.Id == "frontend-2");
    }

    [Fact]
    public async Task A_project_once_cut_starts_its_next_analysis_in_parts()
    {
        var provider = new ByPrompt(p => Parts(p));
        var wyvern = WyvernOn(provider);
        await wyvern.AnalyzeProjectAsync();
        provider.Prompts.Clear();

        await wyvern.AnalyzeProjectAsync();

        provider.Prompts.Should().NotContain(p => p.Contains("return your task breakdown as JSON"),
            "a whole breakdown that was cut would be cut again");
        provider.Prompts.First().Should().Contain("plan it WITHOUT tasks");
    }

    [Fact]
    public async Task An_analysis_that_fits_one_reply_is_not_made_in_parts()
    {
        const string Whole = """{ "projectName": "Shop", "structure": { "architectureNotes": "src/" }, "areas": [ { "name": "Backend", "tasks": [ { "id": "backend-1", "name": "Sign in", "description": "src/auth.ts", "agentType": "typescript" } ] } ] }""";
        var provider = new ByPrompt(p => Reply(Whole));
        var wyvern = WyvernOn(provider);

        await wyvern.AnalyzeProjectAsync();

        wyvern.AnalyzesInParts.Should().BeFalse();
        provider.Prompts.Should().ContainSingle();
    }

    /// <summary>
    /// TASK-331 (CR-41): an area too large for one reply (more than about 15 tasks at 8,192 output tokens) failed the
    /// whole analysis, every cycle. Its tasks are now written in batches, each given the tasks written so far.
    /// </summary>
    private static LlmResponse FrontendInBatches(string prompt)
    {
        if (!prompt.Contains("## YOUR AREA: Frontend"))
            return Parts(prompt);
        if (!prompt.Contains("Write the NEXT tasks"))
            return Reply(Cut, "max_tokens");
        // The first batch writes the shell and the cart page; the second depends on both, reuses an id another area
        // wrote, and finishes the area
        return !prompt.Contains("[frontend-1] Cart page")
            ? Reply("""
                { "tasks": [
                    { "id": "frontend-0", "name": "Page shell", "description": "src/web/shell.ts", "agentType": "typescript" },
                    { "id": "frontend-1", "name": "Cart page", "description": "src/web/cart.ts", "agentType": "typescript", "dependencies": ["backend-1", "frontend-0"] } ],
                  "requirementsCoverage": { "Cart": "frontend-1" }, "more": true }
                """)
            : Reply("""
                { "tasks": [
                    { "id": "core-1", "name": "Page styles", "description": "src/web/styles.ts", "agentType": "typescript" },
                    { "id": "frontend-2", "name": "Checkout page", "description": "src/web/checkout.ts", "agentType": "typescript", "dependencies": ["frontend-1", "core-1"] } ],
                  "requirementsCoverage": { "Checkout": "frontend-2" }, "more": false }
                """);
    }

    [Fact]
    public async Task An_area_cut_on_its_own_is_written_in_batches_given_its_earlier_tasks()
    {
        var provider = new ByPrompt(FrontendInBatches);

        var analysis = await WyvernOn(provider).AnalyzeProjectAsync();

        var frontend = analysis.Areas.Single(a => a.Name == "Frontend").Tasks;
        frontend.Select(t => t.Id).Should().Equal("frontend-0", "frontend-1", "core-1-2", "frontend-2");
        analysis.Areas.SelectMany(a => a.Tasks).Select(t => t.Id).Should().OnlyHaveUniqueItems();
        frontend.Single(t => t.Id == "frontend-2").Dependencies.Should().Equal(["frontend-1", "core-1-2"],
            "a batch depends on the area's earlier batch, and its own renamed task follows the rename");
        analysis.RequirementsCoverage.Keys.Should().BeEquivalentTo(["Sign in", "Cart", "Checkout"]);
        provider.Prompts.Should().NotContain(p => p.Contains("have no task yet"), "the batches covered every requirement");

        var batches = provider.Prompts.Where(p => p.Contains("Write the NEXT tasks")).ToList();
        batches.Should().HaveCount(2, "the second batch said the area was finished");
        batches[0].Should().Contain($"at most {Wyvern.AreaBatchSize}").And.Contain("[backend-1] Sign-in API (Backend)");
        batches[1].Should().Contain("[frontend-0] Page shell (Frontend)", "a batch is told the area's earlier batch");
    }

    [Fact]
    public async Task A_batch_still_cut_is_asked_again_smaller()
    {
        var provider = new ByPrompt(p => p.Contains($"at most {Wyvern.AreaBatchSize} ") ? Reply(Cut, "max_tokens") : FrontendInBatches(p));

        var analysis = await WyvernOn(provider).AnalyzeProjectAsync();

        analysis.Areas.Single(a => a.Name == "Frontend").Tasks.Should().HaveCount(4);
        provider.Prompts.Should().Contain(p => p.Contains($"at most {Wyvern.AreaBatchSize / 2} "));
    }

    [Fact]
    public async Task An_area_cut_even_at_the_smallest_batch_fails_as_cut()
    {
        var provider = new ByPrompt(p => p.Contains("## YOUR AREA: Frontend") ? Reply(Cut, "max_tokens") : Parts(p));

        var act = () => WyvernOn(provider).AnalyzeProjectAsync();

        await act.Should().ThrowAsync<AnalysisCutException>();
        provider.Prompts.Should().Contain(p => p.Contains($"at most {Wyvern.MinAreaBatchSize} "));
    }

    [Fact]
    public async Task A_batch_writing_only_tasks_already_written_ends_the_area()
    {
        const string Again = """
            { "tasks": [ { "id": "frontend-1", "name": "Cart page", "description": "src/web/cart.ts", "agentType": "typescript" } ],
              "requirementsCoverage": { "Cart": "frontend-1" }, "more": true }
            """;
        var provider = new ByPrompt(p => p.Contains("Write the NEXT tasks") ? Reply(Again) : FrontendInBatches(p));

        var analysis = await WyvernOn(provider).AnalyzeProjectAsync();

        analysis.Areas.Single(a => a.Name == "Frontend").Tasks.Select(t => t.Id).Should().Equal(["frontend-1", "frontend-2"],
            "the repeated task is not merged again; the uncovered Checkout gets its task from the gap reply");
        provider.Prompts.Count(p => p.Contains("Write the NEXT tasks")).Should().Be(2,
            "the batch repeating it is not merged and the area is not asked again");
    }

    [Fact]
    public async Task An_outline_that_asks_returns_its_questions_and_writes_no_areas()
    {
        const string Asking = """
            { "projectName": "Shop", "questions": [ { "question": "Which payment provider?", "options": ["Stripe", "PayPal"],
              "allowFreeText": false, "context": "the checkout tasks depend on it", "recommended": "Stripe", "recommendedBecause": "it has a test mode" } ],
              "areas": [ { "name": "Backend", "scope": "the API" } ], "requirements": ["Checkout"] }
            """;
        var provider = new ByPrompt(p => p.Contains("plan it WITHOUT tasks") ? Reply(Asking) : Parts(p));
        var wyvern = WyvernOn(provider);
        wyvern.AnalyzesInParts = true;

        var analysis = await wyvern.AnalyzeProjectAsync(mayAsk: true);

        analysis.Questions.Should().ContainSingle().Which.Recommended.Should().Be("Stripe");
        provider.Prompts.Should().NotContain(p => p.Contains("## YOUR AREA"), "the person answers before the tasks are written");
    }

    /// <summary>TASK-387: the coverage followed only the first area's renames, and named another area's task.</summary>
    [Fact]
    public async Task Coverage_of_the_reply_for_uncovered_requirements_names_the_task_it_meant()
    {
        const string Gaps = """
            { "areas": [ { "name": "Backend", "tasks": [ { "id": "orders-1", "name": "Order API", "description": "src/api/orders.ts", "dependencies": ["frontend-1"] } ] },
                         { "name": "Frontend", "tasks": [ { "id": "frontend-1", "name": "Checkout page", "description": "src/web/checkout.ts" } ] } ],
              "requirementsCoverage": { "Checkout": "frontend-1" } }
            """;
        var provider = new ByPrompt(p => p.Contains("have no task yet") ? Reply(Gaps) : Parts(p));

        var analysis = await WyvernOn(provider).AnalyzeProjectAsync();

        var tasks = analysis.Areas.SelectMany(a => a.Tasks).ToDictionary(t => t.Id);
        tasks["frontend-1"].Name.Should().Be("Cart page");
        tasks["frontend-1-2"].Name.Should().Be("Checkout page");
        analysis.RequirementsCoverage["Checkout"].Should().Be("frontend-1-2");
        tasks["orders-1"].Dependencies.Should().Equal("frontend-1-2");
    }

    /// <summary>TASK-387: an outline whose questions cannot be asked was returned without tasks, and the analysis failed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_outline_whose_questions_cannot_be_asked_is_planned(bool namesAreas)
    {
        var asking = Outline.Replace("\"projectName\"", "\"questions\": [ { \"question\": \"Which one?\" } ], \"projectName\"");
        var askingOnly = """{ "projectName": "Shop", "questions": [ { "question": "Which one?" } ], "areas": [] }""";
        var outlines = 0;
        var provider = new ByPrompt(p => p.Contains("plan it WITHOUT tasks") && outlines++ == 0 ? Reply(namesAreas ? asking : askingOnly) : Parts(p));
        var wyvern = WyvernOn(provider);
        wyvern.AnalyzesInParts = true;

        var analysis = await wyvern.AnalyzeProjectAsync(mayAsk: true);

        analysis.TotalTasks.Should().Be(5);
        analysis.Questions.Should().BeEmpty();
        outlines.Should().Be(namesAreas ? 1 : 2, "an outline that plans is not made again");
    }

    [Fact]
    public void A_coverage_entry_naming_no_task_of_the_whole_is_uncovered()
    {
        var analysis = WyvernAnalysisParts.Start(new WyvernOutline { Areas = [new OutlineArea { Name = "Backend" }] });
        WyvernAnalysisParts.Add(analysis, "Backend",
            [new WyvernTask { Id = "backend-1" }],
            new Dictionary<string, string> { ["Sign in"] = "backend-1", ["Orders"] = "backend-9" });

        WyvernAnalysisParts.Uncovered(analysis, ["Sign in", "Orders", "Search"]).Should().Equal("Orders", "Search");
    }
}
