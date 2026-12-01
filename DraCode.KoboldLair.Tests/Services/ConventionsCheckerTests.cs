using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Services.Checks;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The conventions checker (TASK-219, FEATURE-078 D8): a finished task's change is held to the conventions and
/// hard-to-reverse choices Wyrm recorded for its project (TASK-215), each finding naming the record it breaks. Vocabulary
/// and retired records are not rules here. A project with nothing recorded passes without a model call.
/// </summary>
public class ConventionsCheckerTests : IDisposable
{
    private const string TaskText = "[cli-1] Print the menu (menu.py). Must implement: prints each dish with its price";
    private const string Spec = """
        - Use snake_case for every Python name.
        - All prices are stored as integer cents.
        - A "dish" is one item on the menu.
        - The menu is read from menu.json; there is no database.
        - Indent with tabs.
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_convcheck_{Guid.NewGuid():N}");
    private string ProjectFolder => Path.Combine(_dir, "project");
    private string Workspace => Path.Combine(_dir, "project", "workspace");

    public ConventionsCheckerTests() => Directory.CreateDirectory(Workspace);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private TaskCheckInput Input() => new(new TaskRecord { Id = Guid.NewGuid().ToString(), Task = TaskText }, Workspace, "p");

    private async Task Record()
    {
        var document = ProjectConventions.Merge(new ProjectConventionsDocument(), Spec,
            [
                new ProjectRecordDraft { Kind = "convention", Text = "Python names use snake_case", Source = "Use snake_case for every Python name." },
                new ProjectRecordDraft { Kind = "convention", Text = "Prices are integer cents", Source = "All prices are stored as integer cents." },
                new ProjectRecordDraft { Kind = "term", Text = "dish: one item on the menu", Source = "A \"dish\" is one item on the menu." },
                new ProjectRecordDraft { Kind = "decision", Text = "The menu is read from menu.json; no database", Source = "The menu is read from menu.json; there is no database." },
                new ProjectRecordDraft { Kind = "convention", Text = "Indent with tabs", Source = "Indent with tabs." },
            ], [], DateTime.UtcNow);
        document = ProjectConventions.Merge(document, Spec, [], [new RetiredRecord { Id = "CONV-3", Reason = "PEP 8 now" }], DateTime.UtcNow);
        await ProjectConventions.SaveAsync(ProjectFolder, document);
    }

    private sealed class ScriptedProvider(string reply) : ILlmProvider
    {
        public string? SystemPrompt;
        public string? Message;
        public int Calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt, CancellationToken cancellationToken = default)
        {
            Calls++;
            SystemPrompt = systemPrompt;
            Message = messages.Last().Content?.ToString();
            return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = new List<ContentBlock> { new() { Type = "text", Text = reply } } });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task It_holds_the_change_to_the_active_conventions_and_choices_each_finding_naming_its_record()
    {
        await Record();
        File.WriteAllText(Path.Combine(Workspace, "menu.py"), "import sqlite3\ndef printMenu():\n    price = 3.5\n");
        var model = new ScriptedProvider("""
            { "findings": [
              { "kind": "convention", "text": "CONV-1 Python names use snake_case: printMenu is camelCase", "evidence": "menu.py:2 def printMenu()" },
              { "kind": "decision", "text": "DEC-1 The menu is read from menu.json; no database: the change opens SQLite", "evidence": "menu.py:1 import sqlite3" } ] }
            """);
        var checker = new ConventionsChecker(_ => model, _ => ProjectFolder);

        var findings = await checker.CheckAsync(Input());

        findings.Select(f => (f.Checker, f.Kind)).Should().Equal(("conventions", "convention"), ("conventions", "decision"));
        findings[0].Text.Should().StartWith("CONV-1");
        model.SystemPrompt.Should().Contain("the conventions checker").And.Contain("\"convention\"").And.Contain("\"decision\"");
        model.Message.Should().Contain("CONV-1: Python names use snake_case").And.Contain("CONV-2: Prices are integer cents")
            .And.Contain("DEC-1: The menu is read from menu.json").And.Contain("def printMenu()")
            .And.NotContain("TERM-1", "vocabulary is not a rule on code")
            .And.NotContain("Indent with tabs", "a retired record no longer holds");
    }

    [Fact]
    public async Task A_record_whose_source_left_the_specification_is_not_enforced()
    {
        // TASK-240: CONV-7 "only cash and card" held back work the person had approved after the specification changed
        await Record();
        File.WriteAllText(Path.Combine(ProjectFolder, "specification.md"),
            Spec.Replace("- All prices are stored as integer cents.", "- All prices are stored as decimal euros."));
        File.WriteAllText(Path.Combine(Workspace, "menu.py"), "price = 3.5\n");
        var model = new ScriptedProvider("""{ "findings": [] }""");

        await new ConventionsChecker(_ => model, _ => ProjectFolder).CheckAsync(Input());

        model.Message.Should().Contain("CONV-1: Python names use snake_case").And.Contain("DEC-1: The menu is read from menu.json")
            .And.NotContain("CONV-2", "its source is no longer in the specification");
    }

    [Fact]
    public async Task A_project_whose_every_record_left_the_specification_passes_without_a_model_call()
    {
        await Record();
        File.WriteAllText(Path.Combine(ProjectFolder, "specification.md"), "# Menu\n\nNothing of the old rules is left.\n");
        var model = new ScriptedProvider("""{ "findings": [ { "kind": "convention", "text": "x" } ] }""");

        (await new ConventionsChecker(_ => model, _ => ProjectFolder).CheckAsync(Input())).Should().BeEmpty();
        model.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_project_with_nothing_recorded_passes_without_a_model_call()
    {
        var model = new ScriptedProvider("""{ "findings": [ { "kind": "convention", "text": "x" } ] }""");

        (await new ConventionsChecker(_ => model, _ => ProjectFolder).CheckAsync(Input())).Should().BeEmpty();
        (await new ConventionsChecker(_ => model, _ => null).CheckAsync(Input())).Should().BeEmpty("no project folder, no records");
        model.Calls.Should().Be(0);
    }

    [Fact]
    public async Task It_runs_after_correctness_and_before_comments_and_cannot_run_without_a_model()
    {
        await Record();
        var checker = new ConventionsChecker(_ => null, _ => ProjectFolder);

        checker.Cost.Should().BeGreaterThan(new CorrectnessChecker(_ => null).Cost).And.BeLessThan(new CommentChecker(_ => null).Cost);
        var check = () => checker.CheckAsync(Input());
        await check.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no model*");
    }
}
