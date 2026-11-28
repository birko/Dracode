using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Wyrm keeps a project's conventions, vocabulary and hard-to-reverse choices as lasting records (TASK-215, FEATURE-078 D7):
/// <c>project-conventions.json</c>, read by later checks, with <c>conventions.md</c> rendered for people. A later analysis
/// is given the records and updates them: kept by id, added, or retired with a reason, never deleted. Every record quotes
/// the specification line it came from, and one whose quote is not in the specification is dropped.
/// </summary>
public class ProjectConventionsTests : IDisposable
{
    private const string Spec = """
        # Menu
        - All prices are in EUR, stored as integer cents.
        - Use snake_case for every Python name.
        - A "dish" is one item on the menu; a "course" groups dishes.
        - The menu is stored in SQLite; switching databases later is out of the question.
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_conventions_{Guid.NewGuid():N}");

    public ProjectConventionsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static ProjectRecordDraft Draft(string? id, string kind, string text, string source) =>
        new() { Id = id, Kind = kind, Text = text, Source = source };

    private static readonly DateTime First = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_first_analysis_records_each_kind_with_its_own_ids_and_drops_what_the_specification_does_not_say()
    {
        var document = ProjectConventions.Merge(new ProjectConventionsDocument(), Spec,
            [
                Draft(null, "convention", "Python names use snake_case", "- Use snake_case for every Python name."), // its bullet is not kept
                Draft(null, "convention", "Prices are integer cents in EUR", "All prices are in EUR, stored as integer cents."),
                Draft(null, "term", "dish: one item on the menu", "A \"dish\" is one item on the menu"),
                Draft(null, "decision", "SQLite is the database", "The menu is stored in SQLite; switching databases later is out of the question."),
                Draft(null, "convention", "Use tabs for indentation", "Indent with tabs."),          // not in the specification
                Draft(null, "convention", "Logs are JSON", ""),                                       // no quote
                Draft(null, "opinion", "Code should be nice", "Use snake_case for every Python name."), // unknown kind
            ], [], First);

        document.Entries.Select(e => (e.Id, e.Kind, e.Status)).Should().Equal(
            ("CONV-1", "convention", "active"), ("CONV-2", "convention", "active"), ("TERM-1", "term", "active"), ("DEC-1", "decision", "active"));
        document.Entries[0].Source.Should().Be("Use snake_case for every Python name.");
        document.Entries[0].RecordedAt.Should().Be(First);
    }

    [Fact]
    public void A_later_analysis_keeps_by_id_adds_new_ones_and_retires_only_with_a_reason()
    {
        var earlier = ProjectConventions.Merge(new ProjectConventionsDocument(), Spec,
            [
                Draft(null, "convention", "Python names use snake_case", "Use snake_case for every Python name."),
                Draft(null, "convention", "Prices are integer cents in EUR", "All prices are in EUR, stored as integer cents."),
                Draft(null, "term", "dish: one item on the menu", "A \"dish\" is one item on the menu"),
            ], [], First);
        var changed = Spec.Replace("- Use snake_case for every Python name.\n", "") + "\n- Every module has a docstring.\n";
        var later = First.AddDays(1);

        var document = ProjectConventions.Merge(earlier, changed,
            [
                Draft("CONV-2", "convention", "Prices are integer cents, in EUR", "All prices are in EUR, stored as integer cents."),
                Draft(null, "convention", "Every module has a docstring", "Every module has a docstring."),
                Draft(null, "term", "Dish: one item on the menu", "A \"dish\" is one item on the menu"), // the same term, no id
            ],
            [new RetiredRecord { Id = "CONV-1", Reason = "The specification no longer asks for snake_case" },
             new RetiredRecord { Id = "TERM-1", Reason = "" }],                                         // no reason: kept
            later);

        document.Entries.Select(e => (e.Id, e.Status)).Should().Equal(
            ("CONV-1", "retired"), ("CONV-2", "active"), ("TERM-1", "active"), ("CONV-3", "active"));
        var retired = document.Entries[0];
        retired.RetiredReason.Should().Be("The specification no longer asks for snake_case");
        retired.RetiredAt.Should().Be(later);
        retired.Text.Should().Be("Python names use snake_case", "a retired record is kept as it was");
        document.Entries[1].Text.Should().Be("Prices are integer cents, in EUR", "a kept record may be reworded");
        document.Entries[1].RecordedAt.Should().Be(First);
        document.Entries[3].RecordedAt.Should().Be(later);
    }

    [Fact]
    public void A_record_the_analysis_leaves_out_stays_as_it_was()
    {
        var earlier = ProjectConventions.Merge(new ProjectConventionsDocument(), Spec,
            [Draft(null, "decision", "SQLite is the database", "The menu is stored in SQLite")], [], First);

        var document = ProjectConventions.Merge(earlier, Spec, [], [], First.AddDays(1));

        document.Entries.Should().ContainSingle(e => e.Id == "DEC-1" && e.Status == "active", "leaving it out is not retiring it");
    }

    [Fact]
    public async Task The_records_are_saved_as_json_with_a_readable_page_and_read_back()
    {
        var document = ProjectConventions.Merge(new ProjectConventionsDocument(), Spec,
            [
                Draft(null, "convention", "Python names use snake_case", "Use snake_case for every Python name."),
                Draft(null, "term", "dish: one item on the menu", "A \"dish\" is one item on the menu"),
                Draft(null, "decision", "SQLite is the database", "The menu is stored in SQLite"),
            ], [], First);
        document = ProjectConventions.Merge(document, Spec, [], [new RetiredRecord { Id = "TERM-1", Reason = "Renamed to item" }], First);

        await ProjectConventions.SaveAsync(_dir, document);
        var loaded = await ProjectConventions.LoadAsync(_dir);

        loaded.Entries.Select(e => e.Id).Should().Equal("CONV-1", "TERM-1", "DEC-1");
        var page = await File.ReadAllTextAsync(Path.Combine(_dir, ProjectConventions.PageName));
        page.Should().Contain("## Conventions").And.Contain("**CONV-1** Python names use snake_case")
            .And.Contain("## Vocabulary").And.Contain("## Hard-to-reverse choices").And.Contain("**DEC-1** SQLite is the database")
            .And.Contain("## Retired").And.Contain("TERM-1").And.Contain("Renamed to item")
            .And.Contain("> Use snake_case for every Python name.");
        (await ProjectConventions.LoadAsync(Path.Combine(_dir, "none"))).Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Applying_an_analysis_saves_the_records_and_takes_them_off_the_recommendation()
    {
        var rec = new WyrmRecommendation
        {
            Records = [Draft(null, "convention", "Python names use snake_case", "Use snake_case for every Python name.")]
        };

        var saved = await ProjectConventions.ApplyAsync(_dir, Spec, rec, First);

        saved!.Entries.Should().ContainSingle(e => e.Id == "CONV-1");
        rec.Records.Should().BeNull("the records live in their own file, not in wyrm-recommendation.json");
        (await ProjectConventions.LoadAsync(_dir)).Entries.Should().ContainSingle();
        File.Exists(Path.Combine(_dir, ProjectConventions.PageName)).Should().BeTrue();

        var none = Path.Combine(_dir, "untouched");
        (await ProjectConventions.ApplyAsync(none, Spec, new WyrmRecommendation(), First)).Should().BeNull();
        Directory.Exists(none).Should().BeFalse("an analysis with no records writes nothing");
    }

    private sealed class ScriptedProvider(string reply) : ILlmProvider
    {
        public string? Message;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt, CancellationToken cancellationToken = default)
        {
            Message = messages.Last().Content?.ToString();
            return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = new List<ContentBlock> { new() { Type = "text", Text = reply } } });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Wyrm_is_asked_for_records_only_when_given_the_current_ones_and_they_reach_its_recommendation()
    {
        var earlier = ProjectConventions.Merge(new ProjectConventionsDocument(), Spec,
            [Draft(null, "convention", "Python names use snake_case", "Use snake_case for every Python name.")], [], First);
        var model = new ScriptedProvider("""
            { "AnalysisSummary": "A menu", "Records": [ { "id": "CONV-1", "kind": "convention", "text": "snake_case", "source": "Use snake_case for every Python name." } ],
              "RetiredRecords": [ { "id": "CONV-9", "reason": "gone" } ] }
            """);
        var wyrm = new WyrmPreAnalysisAgent(model, new Birko.AI.AgentOptions());

        var json = await wyrm.AnalyzeSpecificationAsync(Spec, null, ProjectConventions.PromptSection(earlier));
        var rec = System.Text.Json.JsonSerializer.Deserialize<WyrmRecommendation>(json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        model.Message.Should().Contain("PROJECT RECORDS").And.Contain("CONV-1: Python names use snake_case").And.Contain("\"Records\"");
        rec.Records!.Should().ContainSingle(r => r.Id == "CONV-1");
        rec.RetiredRecords!.Should().ContainSingle(r => r.Id == "CONV-9");

        await wyrm.AnalyzeSpecificationAsync(Spec);
        model.Message.Should().NotContain("PROJECT RECORDS", "a project without the lifecycle layer is not asked (TASK-211)")
            .And.NotContain("\"Records\"");
    }
}
