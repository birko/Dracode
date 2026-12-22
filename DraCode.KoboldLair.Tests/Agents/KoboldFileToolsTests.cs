using System.Text.Json;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-312 (CR-44): a Kobold deleted and moved files through <c>run_command</c> with commands that differ by OS, and
/// small models put a whole command line in <c>command</c>. Birko's <c>delete_file</c>, <c>move_file</c> and
/// <c>run_command</c>'s <c>command_line</c> (Birko TASK-1101, TASK-1102) reach a Kobold through Birko's default tools;
/// these tests pin that they do, that the file tools keep to the workspace, and that a shell line runs in the project's
/// command sandbox (TASK-245) like any other command. KoboldLair's own <c>update_plan_step</c> and <c>reflect</c> leave
/// their arguments to their schemas.
/// </summary>
public class KoboldFileToolsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_filetools_{Guid.NewGuid():N}");
    private string Workspace => Path.Combine(_dir, "shop", "workspace");

    public KoboldFileToolsTests() => Directory.CreateDirectory(Workspace);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class NoModel : ILlmProvider
    {
        public string Name => "none";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private Kobold NewKobold()
    {
        var agent = new CodingAgent(new NoModel(), new AgentOptions { WorkingDirectory = Workspace, Verbose = false });
        return new Kobold(agent, "coding");
    }

    private static Tool ToolOf(Kobold kobold, string name) => kobold.Agent.Tools.Single(t => t.Name == name);

    private static IEnumerable<string> SchemaArguments(Tool tool) =>
        JsonDocument.Parse(JsonSerializer.Serialize(tool.InputSchema)).RootElement.GetProperty("properties")
            .EnumerateObject().Select(p => p.Name);

    [Fact]
    public void A_Kobold_is_offered_delete_file_move_file_and_a_shell_line()
    {
        var kobold = NewKobold();

        kobold.Agent.Tools.Select(t => t.Name).Should().Contain(["delete_file", "move_file", "run_command"]);
        SchemaArguments(ToolOf(kobold, "run_command")).Should().Contain("command_line");
    }

    [Fact]
    public async Task Delete_and_move_act_inside_the_workspace_and_refuse_a_path_outside_it()
    {
        var kobold = NewKobold();
        File.WriteAllText(Path.Combine(Workspace, "old.txt"), "x");
        File.WriteAllText(Path.Combine(Workspace, "gone.txt"), "x");
        var outside = Path.Combine(_dir, "outside.txt");
        File.WriteAllText(outside, "keep");

        var moved = await ToolOf(kobold, "move_file").ExecuteAsync(Workspace,
            new() { ["source_path"] = "old.txt", ["destination_path"] = "src/new.txt" });
        var deleted = await ToolOf(kobold, "delete_file").ExecuteAsync(Workspace, new() { ["path"] = "gone.txt" });
        var refused = await ToolOf(kobold, "delete_file").ExecuteAsync(Workspace, new() { ["path"] = "../../outside.txt" });
        var refusedMove = await ToolOf(kobold, "move_file").ExecuteAsync(Workspace,
            new() { ["source_path"] = "src/new.txt", ["destination_path"] = "../../stolen.txt" });

        moved.Should().NotStartWith("Error");
        File.Exists(Path.Combine(Workspace, "src", "new.txt")).Should().BeTrue();
        deleted.Should().NotStartWith("Error");
        File.Exists(Path.Combine(Workspace, "gone.txt")).Should().BeFalse();
        refused.Should().StartWith("Error");
        File.Exists(outside).Should().BeTrue("a path outside the workspace is never deleted");
        refusedMove.Should().StartWith("Error");
        File.Exists(Path.Combine(_dir, "stolen.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task A_shell_line_runs_in_the_projects_command_sandbox()
    {
        Environment.SetEnvironmentVariable("KL_TASK312_SECRET", "do-not-leak");
        try
        {
            var kobold = NewKobold();
            var project = new Project { Name = "shop", OwnerId = "o", Paths = { Output = Path.Combine(_dir, "shop") } };
            // As Drake sets it on every Kobold it summons (Drake.CommandSandboxFor).
            kobold.Agent.CommandSandbox = ProjectCommandSandbox.For(project, requireBoundary: false, bubblewrapAvailable: () => false);
            var line = OperatingSystem.IsWindows()
                ? "echo first&& echo [%KL_TASK312_SECRET%]"
                : "echo first && echo \"[$KL_TASK312_SECRET]\"";

            var output = await ToolOf(kobold, "run_command").ExecuteAsync(Workspace, new() { ["command_line"] = line });

            output.Should().NotStartWith("Error").And.Contain("first", "both commands of the line ran");
            output.Should().NotContain("do-not-leak", "the line runs in the clean environment, without the server's variables");
        }
        finally
        {
            Environment.SetEnvironmentVariable("KL_TASK312_SECRET", null);
        }
    }

    [Fact]
    public void Update_plan_step_and_reflect_leave_their_arguments_to_their_schemas()
    {
        var plan = new KoboldImplementationPlan { ProjectId = "p", Steps = [new ImplementationStep { Index = 1, Title = "a" }] };
        Tool[] tools =
        [
            new UpdatePlanStepTool(plan, service: null),
            new ReflectionTool(plan, planService: null, logger: null, projectId: "p", taskId: "t", koboldId: Guid.NewGuid(),
                agentType: "coding", onEscalation: null, config: null)
        ];

        foreach (var tool in tools)
        {
            var arguments = SchemaArguments(tool).ToList();
            arguments.Should().NotBeEmpty();
            tool.Description.Should().NotContainAny(arguments, $"{tool.Name}'s schema describes its arguments");
            tool.Description.Length.Should().BeLessThan(300);
        }
    }
}
