using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Services.Checks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A task's full description reaches its Kobold, the planner and the checks (TASK-268). Since Feb 2026 the task record
/// kept only its title, so they all worked from "[cli-3] CLI entry point (todo.py)", and the acceptance criteria Wyvern
/// wrote never reached a check. FEATURE-031 D6 changed with it: the intent check settles the criteria, and only where it
/// does not run do they go to a person.
/// </summary>
public class TaskDescriptionTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _workspace = null!;
    private KoboldFactory _kobolds = null!;
    private const string ProjectId = "proj-desc";

    private const string Title = "[api-1] Create authentication service";
    private const string Description =
        "Create authentication service (src/services/AuthService.ts). Must implement: login with email and password, " +
        "refresh token rotation. Exports: AuthService class with login(email, password), refresh(token)";

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_desc_{Guid.NewGuid():N}");
        _workspace = Path.Combine(_dir, "workspace");
        Directory.CreateDirectory(Path.Combine(_workspace, "src", "services"));
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        var projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await projects.InitializeAsync();
        _kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new()
                }
            }
        });
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    // --- what a task asks ------------------------------------------------------------------------

    [Fact]
    public void The_full_text_is_the_title_then_the_description_then_any_reopen_notes()
    {
        var task = new TaskRecord
        {
            Task = Title + "\n\n" + TaskAcceptanceService.ReopenNotePrefix + " 1): Export refresh is not declared.",
            Description = Description
        };

        task.FullText.Should().Be(
            Title + "\n\n" + Description + "\n\n" + TaskAcceptanceService.ReopenNotePrefix + " 1): Export refresh is not declared.");
        new TaskRecord { Task = Title, Description = Description }.FullText.Should().Be(Title + "\n\n" + Description);
        new TaskRecord { Task = Title, Description = "" }.FullText.Should().Be(Title);
        new TaskRecord { Task = Title }.FullText.Should().Be(Title);
    }

    [Fact]
    public void A_rewritten_task_has_no_description_left_to_look_up()
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask(Title);
        task.Description = Description;

        tracker.Rewrite(task, "[api-1] Create the auth service with email reset only", []);

        task.Description.Should().Be("", "the rewritten text is what the task asks now; null would look the old one up");
    }

    [Fact]
    public void The_description_survives_the_task_store_on_create_and_update()
    {
        var task = new TaskRecord { Task = Title, Description = Description };
        var entity = EntityMapper.ToEntity(task, "backend");
        EntityMapper.ToTaskRecord(entity).Description.Should().Be(Description);

        task.Description = "";
        EntityMapper.UpdateEntity(entity, task, "backend");

        EntityMapper.ToTaskRecord(entity).Description.Should().Be("");
    }

    // --- Wyvern writes it ------------------------------------------------------------------------

    private sealed class Canned(string reply) : ILlmProvider
    {
        public string Name => "canned";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = reply }] });

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Wyvern_gives_each_task_it_creates_its_description()
    {
        var specPath = Path.Combine(_dir, SpecificationService.SpecFileName);
        File.WriteAllText(specPath, "# p\n\nAn auth service.");
        var reply = "{\"projectName\":\"p\",\"areas\":[{\"name\":\"api\",\"tasks\":[{\"id\":\"api-1\",\"name\":\"Create authentication service\"," +
            "\"description\":" + System.Text.Json.JsonSerializer.Serialize(Description) + ",\"agentType\":\"typescript\"}]}]}";
        var options = new AgentOptions { WorkingDirectory = _dir, Verbose = false };
        var wyvern = new Wyvern("p", specPath, new WyvernAgent(new Canned(reply), options), "canned",
            new Dictionary<string, string>(), options, _dir);

        await wyvern.AnalyzeProjectAsync();
        var (files, _) = await wyvern.CreateTasksAsync();

        var tracker = new TaskTracker();
        tracker.LoadFromFile(files.Values.Single());
        var task = tracker.GetAllTasks().Should().ContainSingle().Subject;
        task.Task.Should().Be(Title, "the title stays the short line the task files and the board show");
        task.Description.Should().Be(Description);
    }

    // --- Drake hands it on -----------------------------------------------------------------------

    private void WriteAnalysis(string id, string description) =>
        File.WriteAllText(Path.Combine(_dir, "analysis.json"),
            "{\"projectName\":\"p\",\"areas\":[{\"name\":\"api\",\"tasks\":[{\"id\":\"" + id + "\",\"name\":\"x\",\"description\":" +
            System.Text.Json.JsonSerializer.Serialize(description) + "}]}]}");

    private Drake NewDrake(TaskTracker tracker, Action<Drake>? configure = null)
    {
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", "api-tasks.md"), "ollama", projectId: ProjectId,
            acceptance: new VerificationConfiguration { TaskAcceptanceEnabled = true });
        configure?.Invoke(drake);
        return drake;
    }

    [Fact]
    public void A_task_from_before_gets_its_description_from_the_analysis_and_one_it_cannot_find_is_marked_none()
    {
        WriteAnalysis("api-1", Description);
        var tracker = new TaskTracker();
        var known = tracker.AddTask(Title);
        var unknown = tracker.AddTask("[fix-1] Fix what made task api-1 fail");
        var rewritten = tracker.AddTask("[api-1] Rewritten");
        rewritten.Description = "";
        var drake = NewDrake(tracker);

        drake.EnsureDescription(known);
        drake.EnsureDescription(unknown);
        drake.EnsureDescription(rewritten);

        known.Description.Should().Be(Description);
        unknown.Description.Should().Be("", "looked up once, not on every use");
        rewritten.Description.Should().Be("", "a rewritten task keeps its own text");
    }

    [Fact]
    public async Task The_Kobold_is_given_the_full_text_and_plans_from_it()
    {
        WriteAnalysis("api-1", Description);
        var tracker = new TaskTracker();
        var task = tracker.AddTask(Title);

        var kobold = await NewDrake(tracker).SummonKoboldAsync(task, "typescript");

        kobold!.TaskDescription.Should().Be(Title + "\n\n" + Description);
    }

    [Fact]
    public async Task The_acceptance_check_holds_the_task_to_the_exports_its_description_promises()
    {
        File.WriteAllText(Path.Combine(_workspace, "src", "services", "AuthService.ts"), "export class AuthService {\n  login(email, password) {}\n}\n");

        var result = await new TaskAcceptanceService().EvaluateAsync(new TaskRecord { Task = Title, Description = Description }, _workspace);

        result.Unmet.Should().ContainSingle().Which.Should().Contain("refresh");
        result.CriteriaToJudge.Should().Contain("refresh token rotation");
        (await new TaskAcceptanceService().EvaluateAsync(new TaskRecord { Task = Title }, _workspace))
            .Unmet.Should().BeEmpty("the title alone promises nothing a check can hold it to");
    }

    // --- FEATURE-031 D6: the intent check settles the criteria -----------------------------------

    private sealed class Judge(bool settles, bool throws = false, params string[] findings) : ITaskChecker
    {
        public string Name => settles ? "intent" : "other";
        public int Cost => 10;
        public bool SettlesCriteria => settles;
        public Task<IReadOnlyList<TaskFinding>> CheckAsync(TaskCheckInput input, CancellationToken cancellationToken = default) =>
            throws
                ? throw new InvalidOperationException("model down")
                : Task.FromResult<IReadOnlyList<TaskFinding>>(findings.Select(f => new TaskFinding(Name, "missing", f)).ToList());
    }

    [Fact]
    public async Task The_runner_reports_the_criteria_judged_only_when_a_settling_checker_ran_to_its_end()
    {
        var input = new TaskCheckInput(new TaskRecord { Task = Title }, _workspace, ProjectId);

        (await new TaskCheckRunner([new Judge(true)]).RunAsync(input)).CriteriaJudged.Should().BeTrue();
        (await new TaskCheckRunner([new Judge(true, findings: "refresh is a stub")]).RunAsync(input)).CriteriaJudged.Should().BeTrue();
        (await new TaskCheckRunner([new Judge(true, throws: true)]).RunAsync(input)).CriteriaJudged.Should().BeFalse();
        (await new TaskCheckRunner([new Judge(false)]).RunAsync(input)).CriteriaJudged.Should().BeFalse();
        new IntentChecker(_ => null).SettlesCriteria.Should().BeTrue();
        ((ITaskChecker)new CorrectnessChecker(_ => null)).SettlesCriteria.Should().BeFalse();
    }

    private (Drake Drake, TaskTracker Tracker, TaskRecord Task, List<PendingDecision> Cards) Finished(params ITaskChecker[] checkers)
    {
        File.WriteAllText(Path.Combine(_workspace, "src", "services", "AuthService.ts"),
            "export class AuthService {\n  login(email, password) {}\n  refresh(token) {}\n}\n");
        var tracker = new TaskTracker();
        var task = tracker.AddTask(Title);
        task.Description = Description;
        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        var cards = new List<PendingDecision>();
        var decisions = new SqlPendingDecisionRepository(Path.Combine(_dir, "koboldlair.db"));
        decisions.InitializeAsync().GetAwaiter().GetResult();
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", "api-tasks.md"), "ollama", projectId: ProjectId,
            pendingDecisions: decisions, onDecisionRequired: (_, d) => cards.Add(d),
            acceptance: new VerificationConfiguration { TaskAcceptanceEnabled = true });
        if (checkers.Length > 0)
        {
            drake.TaskChecks = new TaskCheckRunner(checkers);
            drake.LifecycleEnabled = () => true;
        }
        return (drake, tracker, task, cards);
    }

    private Kobold Done(TaskRecord task)
    {
        var kobold = _kobolds.CreateKobold("ollama", "typescript", new AgentOptions { WorkingDirectory = _workspace }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(task.Id), task.FullText, ProjectId);
        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(kobold, KoboldStatus.Done);
        return kobold;
    }

    [Fact]
    public async Task With_the_intent_check_passing_the_criteria_are_met_and_no_person_is_asked()
    {
        var (drake, _, task, cards) = Finished(new Judge(true));

        await drake.SyncTaskFromKoboldAsync(Done(task));

        task.Status.Should().Be(TaskStatus.Done);
        cards.Should().BeEmpty();
    }

    [Fact]
    public async Task An_intent_check_that_could_not_run_leaves_the_criteria_to_a_person()
    {
        var (drake, _, task, cards) = Finished(new Judge(true, throws: true));

        await drake.SyncTaskFromKoboldAsync(Done(task));

        task.Status.Should().Be(TaskStatus.Verify);
        cards.Should().ContainSingle().Which.Question.Should().Contain("refresh token rotation").And.Contain("could not run");
    }

    [Fact]
    public async Task Without_the_checkers_the_criteria_go_to_a_person_as_before()
    {
        var (drake, _, task, cards) = Finished();

        await drake.SyncTaskFromKoboldAsync(Done(task));

        task.Status.Should().Be(TaskStatus.Verify, "FEATURE-031 D4 where nothing judged them");
        cards.Should().ContainSingle().Which.Question.Should().Contain("login with email and password");
    }

    [Fact]
    public async Task An_unmet_criterion_the_intent_check_reports_reopens_the_task()
    {
        var (drake, _, task, cards) = Finished(new Judge(true, findings: "refresh token rotation: refresh never rotates the token"));

        await drake.SyncTaskFromKoboldAsync(Done(task));

        task.Status.Should().Be(TaskStatus.Unassigned);
        task.Task.Should().Contain("refresh never rotates the token");
        cards.Should().BeEmpty();
    }

    [Fact]
    public async Task A_task_checked_without_a_run_first_gets_its_description_at_the_check()
    {
        // Orphan recovery checks a finished task no Kobold was summoned for in this process
        WriteAnalysis("api-1", Description);
        var (drake, _, task, cards) = Finished();
        task.Description = null;

        await drake.SyncTaskFromKoboldAsync(Done(task));

        cards.Should().ContainSingle().Which.Question.Should().Contain("refresh token rotation");
    }

    /// <summary>Records what it was asked, and finds nothing.</summary>
    private sealed class Recording : ILlmProvider
    {
        public string? Prompt { get; private set; }
        public string Name => "recording";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Prompt = messages[0].GetText();
            return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "{ \"findings\": [] }" }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_checker_is_asked_with_the_full_description_and_reads_the_files_it_names()
    {
        File.WriteAllText(Path.Combine(_workspace, "src", "services", "AuthService.ts"), "export class AuthService { refresh(token) {} }");
        var provider = new Recording();
        var input = new TaskCheckInput(new TaskRecord { Task = Title, Description = Description }, _workspace, ProjectId);

        await new IntentChecker(_ => provider).CheckAsync(input);

        provider.Prompt.Should().Contain("refresh token rotation", "the checker judges what the description asked")
            .And.Contain("export class AuthService { refresh(token) {} }", "a file named only in the description is read");
    }

    [Fact]
    public async Task A_tasks_targets_are_what_its_title_and_first_sentence_name_not_every_file_it_mentions()
    {
        // Found live (todo-cli-3): the storage task was reopened for "todos.json, todo.py, test_todo.py missing", files
        // its description names only as context: the data file, and the tasks that use it
        File.WriteAllText(Path.Combine(_workspace, "storage.py"), "class TodoStore:\n    pass\n");
        var task = new TaskRecord
        {
            Task = "[todo-storage-1] JSON persistence module (storage.py)",
            Description = "Create storage.py, the sole owner of persistence. It manages a JSON file (default name todos.json) " +
                "whose path todo.py resolves next to the script; test_todo.py points it at tmp_path."
        };

        var result = await new TaskAcceptanceService().EvaluateAsync(task, _workspace);

        result.Unmet.Should().BeEmpty();
        result.Checked.Should().Contain("Target file storage.py exists.");
        TaskAcceptanceService.TargetText(task).Should().Be("[todo-storage-1] JSON persistence module (storage.py)", "the title names it");
    }

    [Fact]
    public void A_title_naming_no_file_falls_back_to_the_first_sentence_and_reopen_notes_never_count()
    {
        var oneSentence = new TaskRecord { Task = "[a-1] Thing\n\n" + TaskAcceptanceService.ReopenNotePrefix + " 1): x.py is missing", Description = "Create a.py with run()" };
        TaskAcceptanceService.TargetText(oneSentence).Should().Be("[a-1] Thing\nCreate a.py with run()");
        TaskAcceptanceService.TargetText(new TaskRecord { Task = "[a-1] Thing (a.py)", Description = "Create a.py; b.py is another task's." })
            .Should().Be("[a-1] Thing (a.py)");
    }

    [Fact]
    public async Task Context_files_bare_names_and_an_empty_package_marker_are_not_unmet()
    {
        // Found live (todo-cli-4): "todoapp/__init__.py is empty" and "render.py is missing" for the render task, whose
        // first sentence named the package skeleton storage-1 creates and the bare name of its own file
        Directory.CreateDirectory(Path.Combine(_workspace, "todoapp"));
        File.WriteAllText(Path.Combine(_workspace, "todoapp", "__init__.py"), "");
        File.WriteAllText(Path.Combine(_workspace, "todoapp", "render.py"), "def red(t): return t" + "\n");
        var task = new TaskRecord
        {
            Task = "[render-1] Terminal output formatting module (todoapp/render.py) (depends on: storage-1)",
            Description = "Create the ANSI terminal formatting module todoapp/render.py (the todoapp package skeleton, " +
                "todoapp/__init__.py, is created by storage-1 - this task only adds render.py)."
        };

        var result = await new TaskAcceptanceService().EvaluateAsync(task, _workspace);

        result.Unmet.Should().BeEmpty();
        result.Checked.Should().Equal("Target file todoapp/render.py exists.");

        // Named as a task's own target, an empty __init__.py is fine; any other empty target is not
        var package = await new TaskAcceptanceService().EvaluateAsync(new TaskRecord { Task = "[pkg-1] Package (todoapp/__init__.py)" }, _workspace);
        package.Unmet.Should().BeEmpty();
        File.WriteAllText(Path.Combine(_workspace, "todoapp", "storage.py"), "");
        var empty = await new TaskAcceptanceService().EvaluateAsync(new TaskRecord { Task = "[s-1] Storage (todoapp/storage.py)" }, _workspace);
        empty.Unmet.Should().Equal("Target file todoapp/storage.py is empty.");
    }

    [Fact]
    public void A_bare_name_of_a_path_already_named_is_that_file()
    {
        TaskAcceptanceService.TargetPaths("Create todoapp/render.py; this task only adds render.py and main.py")
            .Should().Equal("todoapp/render.py", "main.py");
    }

    [Fact]
    public async Task A_prose_public_api_the_intent_check_passed_needs_no_person()
    {
        // Found live (todo-cli-4): the render task passed every checker and still waited on a person for
        // "Exports clause not understood", its Public API written as prose
        var (drake, _, task, cards) = Finished(new Judge(true));
        task.Description = "Create the authentication service (src/services/AuthService.ts). Public API: " +
            "\"N. text\" lines for pending items, \"N. [done] text\" for done ones, red when the stream is a terminal";

        await drake.SyncTaskFromKoboldAsync(Done(task));

        task.Status.Should().Be(TaskStatus.Done);
        cards.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_the_intent_check_a_prose_public_api_goes_to_a_person()
    {
        var (drake, _, task, cards) = Finished();
        task.Description = "Create the authentication service (src/services/AuthService.ts). Public API: " +
            "\"N. text\" lines for pending items, \"N. [done] text\" for done ones, red when the stream is a terminal";

        await drake.SyncTaskFromKoboldAsync(Done(task));

        cards.Should().ContainSingle().Which.Question.Should().Contain("Exports clause not understood");
    }
}
