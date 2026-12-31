using System.Reflection;
using System.Text.Json;
using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using AgentBase = Birko.AI.Agents.Agent;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-308 (CR-40): the Kobold planner held <c>create_implementation_plan</c> only, so for a task changing existing
/// code it guessed the files' contents from their names and a regex extract of their exports, and the Kobold escalated
/// WrongApproach when the plan did not match the file. It now holds the overseer's read-only tools (TASK-204) and
/// <see cref="KoboldPlannerAgent.PlannerTurns"/> turns. Drake's one planner is shared across its tasks while a feature
/// task works in its own worktree, so each plan runs on <see cref="KoboldPlannerAgent.InWorkspace"/>: a copy reading the
/// task's workspace. These tests read the file through a scripted planner and check where it was read from.
/// </summary>
public class KoboldPlannerReadToolsTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _shared = null!;
    private string _taskWorkspace = null!;
    private const string ProjectId = "proj-planner-reads";
    private const string Sentinel = "export function login(user) { return SENTINEL_FROM_THE_TASK_WORKSPACE; }";

    public Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_planner_reads_{Guid.NewGuid():N}");
        _shared = Path.Combine(_dir, "workspace");
        _taskWorkspace = Path.Combine(_dir, ".worktrees", "feature-auth", "workspace");
        Directory.CreateDirectory(_shared);
        Directory.CreateDirectory(_taskWorkspace);
        File.WriteAllText(Path.Combine(_shared, "auth.js"), "export function login(user) { return OLD_MAIN_COPY; }");
        File.WriteAllText(Path.Combine(_taskWorkspace, "auth.js"), Sentinel);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    /// <summary>Reads auth.js, then plans; keeps every tool result it was sent.</summary>
    private sealed class ReadThenPlan : ILlmProvider
    {
        private int _calls;
        public List<string> ToolResults { get; } = [];
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            var last = messages.Last();
            if (last.Role == "user" && last.Content is not string)
                ToolResults.Add(JsonSerializer.Serialize(last.Content));
            return Task.FromResult(Interlocked.Increment(ref _calls) switch
            {
                1 => Call("read-1", "read_file", new Dictionary<string, object> { ["file_path"] = "auth.js" }),
                2 => Call("plan-1", "create_implementation_plan", new Dictionary<string, object>
                {
                    ["steps"] = JsonDocument.Parse(
                        """[{"title":"Add logout","description":"next to login","files_to_modify":["auth.js"]}]""").RootElement.Clone()
                }),
                _ => new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "planned" }] }
            });
        }

        private static LlmResponse Call(string id, string name, Dictionary<string, object> input) => new()
        {
            StopReason = "tool_use",
            Content = [new ContentBlock { Type = "tool_use", Id = id, Name = name, Input = input }]
        };

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private KoboldPlannerAgent SharedPlanner(ILlmProvider provider) =>
        new(provider, new AgentOptions { WorkingDirectory = _shared, MaxIterations = 3, Verbose = false });

    [Fact]
    public void The_planner_reads_and_plans_and_never_writes_or_runs_anything()
    {
        var names = SharedPlanner(new ReadThenPlan()).Tools.Select(t => t.Name).ToList();

        names.Should().BeEquivalentTo(["create_implementation_plan", "list_files", "read_file", "search_code"]);
        names.Should().NotContain(["write_file", "edit_file", "append_to_file", "delete_file", "move_file",
            "run_command", "ask_user", "display_text", "ask_human"]);
    }

    [Fact]
    public void The_prompt_says_to_read_a_file_before_planning_a_change_to_it()
    {
        var prompt = (string)typeof(AgentBase).GetProperty("SystemPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(SharedPlanner(new ReadThenPlan()))!;

        prompt.Should().Contain("Before planning a change to a file that exists, read it with read_file");
    }

    [Fact]
    public async Task A_plan_reads_the_task_workspace_not_the_shared_planners()
    {
        var provider = new ReadThenPlan();

        var plan = await SharedPlanner(provider).InWorkspace(_taskWorkspace).CreatePlanAsync(ProjectId, "t1", "Add logout to auth.js");

        plan.Steps.Should().ContainSingle().Which.Title.Should().Be("Add logout");
        provider.ToolResults.Should().Contain(r => r.Contains("SENTINEL_FROM_THE_TASK_WORKSPACE"));
        provider.ToolResults.Should().NotContain(r => r.Contains("OLD_MAIN_COPY"));
    }

    [Fact]
    public async Task A_revision_reads_the_task_workspace_too()
    {
        var provider = new ReadThenPlan();
        var plan = new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = "t1", TaskDescription = "Add logout to auth.js",
            Steps = [new ImplementationStep { Index = 1, Title = "Guess", Status = StepStatus.Failed }]
        };
        var alert = new EscalationAlert { Type = EscalationType.WrongApproach, Summary = "the file is not what the plan said" };

        var revised = await SharedPlanner(provider).InWorkspace(_taskWorkspace).RevisePlanAsync(plan, [], alert);

        revised.Should().NotBeNull();
        provider.ToolResults.Should().Contain(r => r.Contains("SENTINEL_FROM_THE_TASK_WORKSPACE"));
    }

    private async Task<KoboldFactory> KoboldsAsync()
    {
        var projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await projects.InitializeAsync();
        return new KoboldFactory(projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Providers =
            [
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = ["all"], Configuration = new()
                }
            ]
        });
    }

    [Fact]
    public async Task A_Kobold_in_a_worktree_plans_from_its_worktree()
    {
        var kobolds = await KoboldsAsync();
        var registry = new ProjectRepository(_dir);
        registry.Add(new Project { Id = ProjectId, Name = "shop", OwnerId = "o", Paths = { Output = _dir } });
        var plans = new KoboldPlanService(_dir, projectRepository: registry, debounceIntervalMs: 0);
        var provider = new ReadThenPlan();
        var kobold = kobolds.CreateKobold("ollama", "javascript", new AgentOptions { WorkingDirectory = _taskWorkspace }, projectId: ProjectId);
        kobold.AssignTask(Guid.NewGuid(), "Add logout to auth.js", ProjectId);

        // Drake's planner works in the project's workspace; the Kobold's run is in the feature worktree
        await kobold.EnsurePlanAsync(plans, SharedPlanner(provider));

        provider.ToolResults.Should().Contain(r => r.Contains("SENTINEL_FROM_THE_TASK_WORKSPACE"));
        provider.ToolResults.Should().NotContain(r => r.Contains("OLD_MAIN_COPY"));
    }

    [Fact]
    public async Task Drakes_revision_planner_reads_the_live_Kobolds_workspace_else_the_projects()
    {
        var kobolds = await KoboldsAsync();
        var tracker = new TaskTracker();
        var drake = new Drake(kobolds, tracker, Path.Combine(_dir, "tasks", "backend-tasks.md"), "ollama",
            projectId: ProjectId, planService: new KoboldPlanService(_dir, debounceIntervalMs: 0),
            plannerAgent: SharedPlanner(new ReadThenPlan()));
        var task = tracker.AddTask("[api-1] Add logout to auth.js");
        var kobold = kobolds.CreateKobold("ollama", "javascript", new AgentOptions
        {
            WorkingDirectory = _taskWorkspace, AllowedExternalPaths = [Path.Combine(_dir, "granted")]
        }, projectId: ProjectId);

        var live = (await drake.PlannerForAsync(task.Id, kobold)).Agent;
        live.WorkingDirectory.Should().Be(_taskWorkspace);
        live.Options.AllowedExternalPaths.Should().Equal(Path.Combine(_dir, "granted"));

        // No live run and no git: the project's workspace, as the shared planner had
        var parked = (await drake.PlannerForAsync(task.Id, null)).Agent;
        Path.GetFullPath(parked.WorkingDirectory).TrimEnd(Path.DirectorySeparatorChar)
            .Should().Be(Path.GetFullPath(_shared).TrimEnd(Path.DirectorySeparatorChar));
    }
}
