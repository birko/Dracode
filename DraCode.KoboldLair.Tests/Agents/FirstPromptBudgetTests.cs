using System.Text;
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
/// TASK-296 (CR-27): a Kobold's first prompt carried the whole specification and listed every workspace file outside a
/// root-level <c>node_modules</c>, and a read's result came back whole, so a large specification, a nested dependency
/// folder or one big file overflowed the model's context; the provider's 400 failed the task. The first prompt now has a
/// budget and names what it cut; a read over Birko's cap (TASK-1100) comes back cut and the run goes on.
/// </summary>
public class FirstPromptBudgetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_budget_{Guid.NewGuid():N}");

    public FirstPromptBudgetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class ScriptedProvider(Func<int, LlmResponse> script) : ILlmProvider
    {
        public List<List<Message>> Calls { get; } = [];
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls.Add([.. messages]);
            return Task.FromResult(script(Calls.Count));
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static readonly LlmResponse Done = new()
    {
        StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Done." }]
    };

    private static LlmResponse Call(string tool, Dictionary<string, object> input) => new()
    {
        StopReason = "tool_use",
        Content = [new ContentBlock { Type = "tool_use", Id = "t1", Name = tool, Input = input }]
    };

    /// <summary>A specification of about 120,000 characters in 40 sections, three times the budget.</summary>
    private static string LargeSpecification()
    {
        var sb = new StringBuilder("# Spec\n\n");
        for (var i = 1; i <= 40; i++)
        {
            sb.Append($"## Section {i:00}\n\n");
            for (var line = 0; line < 30; line++)
                sb.Append($"- Requirement {i}.{line}: the export writes every task as one CSV row, quoted as RFC 4180 says.\n");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private (Kobold Kobold, ScriptedProvider Provider) KoboldWith(string specification, Func<int, LlmResponse> script, bool withPlan)
    {
        var provider = new ScriptedProvider(script);
        var kobold = new Kobold(new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false }), "coding");
        kobold.AssignTask(Guid.NewGuid(), "[cli-1] add the export command", "proj", specification, specificationText: specification);
        if (withPlan)
            kobold.ImplementationPlan = new KoboldImplementationPlan
            {
                ProjectId = "proj",
                Steps = [new ImplementationStep { Index = 1, Title = "add the command" }]
            };
        return (kobold, provider);
    }

    [Fact]
    public async Task A_planless_first_prompt_cuts_a_large_specification_and_names_what_it_left_out()
    {
        var specification = LargeSpecification();
        var (kobold, provider) = KoboldWith(specification, _ => Done, withPlan: false);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2);

        var first = provider.Calls[0][0].GetText();
        first.Length.Should().BeLessThan(FirstPromptBudget.SpecificationCharacters + 5_000);
        first.Should().Contain("## Section 01").And.NotContain("## Section 40")
            .And.Contain("was cut to fit this prompt").And.Contain("\"Section 20\"").And.Contain("more sections")
            .And.Contain(FirstPromptBudget.Marker(specification));
        first.Should().Contain("add the export command", "the task itself is never cut");
    }

    [Fact]
    public async Task A_plan_run_cuts_the_specification_and_lists_no_dependency_or_build_folder_at_any_depth()
    {
        var specification = LargeSpecification();
        foreach (var path in new[] { "src/app.ts", "web/node_modules/left-pad/index.js", "lib/bin/Debug/app.dll",
                                     "lib/obj/project.assets.json", "pkg/.git/HEAD" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_dir, path))!);
            File.WriteAllText(Path.Combine(_dir, path), "x");
        }
        var (kobold, provider) = KoboldWith(specification, _ => Done, withPlan: true);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2);

        var first = provider.Calls[0][0].GetText();
        first.Should().Contain("src/app.ts").And.Contain("was cut to fit this prompt");
        first.Should().NotContainAny("left-pad", "app.dll", "project.assets.json", "pkg/.git");
    }

    [Fact]
    public async Task A_workspace_list_over_its_budget_names_how_many_files_it_left_out()
    {
        var count = FirstPromptBudget.WorkspaceFiles + 25;
        Directory.CreateDirectory(Path.Combine(_dir, "gen"));
        for (var i = 0; i < count; i++)
            File.WriteAllText(Path.Combine(_dir, "gen", $"file{i:0000}.ts"), "x");
        var (kobold, provider) = KoboldWith("# Spec\n\nExport tasks as CSV.", _ => Done, withPlan: true);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2);

        var first = provider.Calls[0][0].GetText();
        first.Should().Contain("gen/file0000.ts").And.NotContain($"gen/file{count - 1:0000}.ts")
            .And.Contain("…and 25 more files not listed here");
    }

    [Fact]
    public void A_resumed_conversation_given_the_specification_cut_is_not_told_it_changed()
    {
        var specification = LargeSpecification();
        var (kobold, _) = KoboldWith(specification, _ => Done, withPlan: false);
        var given = FirstPromptBudget.Specification(specification, specification);

        kobold.SpecificationChangeNote([new Message { Role = "user", Content = given }]).Should().BeNull();

        var older = FirstPromptBudget.Specification(specification.Replace("RFC 4180", "RFC 9999"), specification.Replace("RFC 4180", "RFC 9999"));
        var note = kobold.SpecificationChangeNote([new Message { Role = "user", Content = older }]);
        note.Should().NotBeNull("a conversation given another version is told");
        note!.Length.Should().BeLessThan(FirstPromptBudget.SpecificationCharacters + 1_000, "the note is under the same budget");
    }

    [Fact]
    public void Only_the_specification_text_is_cut_and_what_Drake_put_around_it_stays()
    {
        var specification = LargeSpecification();
        var context = "## ⛔ PROJECT CONSTRAINTS (MUST NOT VIOLATE)\n\n- **No network calls**\n\n# Full Project Specification\n\n" +
                      specification + "\n## External Referenced Projects\n\nCreate nothing outside the workspace.\n";

        var cut = FirstPromptBudget.Specification(context, specification);

        cut.Length.Should().BeLessThanOrEqualTo(FirstPromptBudget.SpecificationCharacters + 1_000);
        cut.Should().StartWith("## ⛔ PROJECT CONSTRAINTS").And.Contain("was cut to fit this prompt")
            .And.EndWith("Create nothing outside the workspace.\n");
    }

    [Fact]
    public async Task A_read_of_a_file_over_the_tool_result_cap_comes_back_cut_and_the_run_goes_on()
    {
        File.WriteAllText(Path.Combine(_dir, "big.txt"), string.Concat(Enumerable.Repeat("0123456789abcdef\n", 10_000)));
        var (kobold, provider) = KoboldWith("# Spec\n\nExport tasks as CSV.",
            call => call == 1 ? Call("read_file", new() { ["file_path"] = "big.txt" }) : Done, withPlan: false);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 3);

        provider.Calls.Should().HaveCount(2, "the model hears the read and answers");
        var result = JsonSerializer.SerializeToElement(provider.Calls[1].Last().Content).EnumerateArray()
            .Single(r => r.GetProperty("tool_use_id").GetString() == "t1").GetProperty("content").GetString()!;
        result.Length.Should().BeLessThanOrEqualTo(new AgentOptions().MaxToolResultCharacters);
        kobold.Status.Should().Be(KoboldStatus.Done);
    }
}
