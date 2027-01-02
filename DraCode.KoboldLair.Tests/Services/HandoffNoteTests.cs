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
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services.Checks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A finished task leaves a handoff note for the tasks that depend on it (TASK-274): written when it is done, stored with
/// it, and read by its dependents, in any area; their own dependents hear its interface.
/// </summary>
public class HandoffNoteTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _workspace = null!;
    private KoboldFactory _kobolds = null!;
    private const string ProjectId = "proj-handoff";

    private const string ApiNote = """
        ## Interface
        - GET /api/users returns 200 with [{ "id": 1, "name": "Ann" }]
        ## Choices
        - SQLite through users.db
        ## Unfinished or fragile
        - No paging yet
        ## Do not redo
        - The users table and its seed
        """;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_handoff_{Guid.NewGuid():N}");
        _workspace = Path.Combine(_dir, "workspace");
        Directory.CreateDirectory(_workspace);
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

    // --- the note's shape ------------------------------------------------------------------------

    [Fact]
    public void A_reply_keeps_its_four_sections_in_order_and_drops_what_comes_before()
    {
        var note = HandoffNote.Parse("Here is the note:\n## Choices\n- SQLite\n## Interface\n- GET /api/users\n## Do not redo\n");

        note.Should().Be("## Interface\n- GET /api/users\n\n## Choices\n- SQLite\n\n## Do not redo\nNone.");
    }

    [Fact]
    public void A_reply_without_the_sections_is_no_note()
    {
        HandoffNote.Parse("I built the users API.").Should().BeNull();
        HandoffNote.Parse("").Should().BeNull();
    }

    [Fact]
    public void A_long_note_is_cut()
    {
        var note = HandoffNote.Parse("## Interface\n" + new string('x', 10_000))!;

        note.Length.Should().BeLessThan(HandoffNote.MaxChars + 20);
        note.Should().EndWith("(cut)");
    }

    [Fact]
    public void The_interface_section_is_what_reaches_tasks_further_down()
    {
        HandoffNote.Interface(ApiNote).Should().Be("- GET /api/users returns 200 with [{ \"id\": 1, \"name\": \"Ann\" }]");
        HandoffNote.Interface("## Interface\nNone.\n## Choices\n- x").Should().BeNull();
        HandoffNote.Interface(null).Should().BeNull();
    }

    // --- writing it ------------------------------------------------------------------------------

    private sealed class Writer(string? note, bool throws = false) : IHandoffNoteWriter
    {
        public TaskCheckInput? Input { get; private set; }

        public Task<string?> WriteAsync(TaskCheckInput input, IReadOnlyList<string> stepOutputs, CancellationToken cancellationToken = default)
        {
            Input = input;
            return throws ? throw new InvalidOperationException("model down") : Task.FromResult(note);
        }
    }

    private Kobold Done(TaskRecord task)
    {
        var kobold = _kobolds.CreateKobold("ollama", "python", new AgentOptions { WorkingDirectory = _workspace }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(task.Id), task.FullText, ProjectId);
        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(kobold, KoboldStatus.Done);
        return kobold;
    }

    private Drake NewDrake(TaskTracker tracker, string area = "api") =>
        new(_kobolds, tracker, Path.Combine(_dir, "tasks", $"{area}-tasks.md"), "ollama", projectId: ProjectId);

    [Fact]
    public async Task A_finished_task_stores_its_note()
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Users API");
        tracker.UpdateTask(task, TaskStatus.Working, "python");
        var writer = new Writer(ApiNote);
        var drake = NewDrake(tracker);
        drake.HandoffNotes = writer;

        await drake.SyncTaskFromKoboldAsync(Done(task));

        task.Status.Should().Be(TaskStatus.Done);
        task.HandoffNote.Should().Be(ApiNote);
        writer.Input!.WorkspacePath.Should().Be(_workspace);
        var reloaded = new TaskTracker();
        reloaded.LoadFromFile(Path.Combine(_dir, "tasks", "api-tasks.md"));
        reloaded.GetAllTasks().Single().HandoffNote.Should().Be(ApiNote, "the note survives a restart");
    }

    [Fact]
    public async Task A_note_that_cannot_be_written_leaves_none_and_the_task_done()
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Users API");
        tracker.UpdateTask(task, TaskStatus.Working, "python");
        task.HandoffNote = "## Interface\n- what an earlier run built"; // this run redid it (TASK-404)
        var drake = NewDrake(tracker);
        drake.HandoffNotes = new Writer(null, throws: true);

        await drake.SyncTaskFromKoboldAsync(Done(task));

        task.Status.Should().Be(TaskStatus.Done);
        task.HandoffNote.Should().BeNull();
    }

    [Fact]
    public async Task Without_a_writer_no_note_is_written()
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Users API");
        tracker.UpdateTask(task, TaskStatus.Working, "python");

        await NewDrake(tracker).SyncTaskFromKoboldAsync(Done(task));

        task.Status.Should().Be(TaskStatus.Done);
        task.HandoffNote.Should().BeNull();
    }

    [Fact]
    public async Task The_writer_reads_the_task_its_step_outputs_and_its_files()
    {
        File.WriteAllText(Path.Combine(_workspace, "users.py"), "def list_users():\n    return [{'id': 1, 'name': 'Ann'}]\n");
        var input = new TaskCheckInput(new TaskRecord { Task = "[api-1] Users API (users.py)" }, _workspace, ProjectId, ["users.py"]);

        var material = await HandoffNoteWriter.MaterialAsync(input, ["Step 1 (Write users.py): wrote list_users"]);

        material.Should().Contain("[api-1] Users API").And.Contain("wrote list_users").And.Contain("def list_users()");
    }

    [Fact]
    public async Task The_writer_keeps_what_the_model_wrote_in_the_four_sections()
    {
        var provider = new Scripted("Sure.\n" + ApiNote);
        var writer = new HandoffNoteWriter(_ => provider);

        var note = await writer.WriteAsync(new TaskCheckInput(new TaskRecord { Task = "[api-1] Users API" }, _workspace, ProjectId), []);

        note.Should().StartWith("## Interface").And.Contain("GET /api/users").And.Contain("## Do not redo");
        provider.Prompt.Should().Contain("## Interface").And.Contain("[api-1] Users API");
    }

    private sealed class Scripted(string reply) : ILlmProvider
    {
        public string? Prompt { get; private set; }
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Prompt = messages[0].GetText();
            return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = reply }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // --- reading it ------------------------------------------------------------------------------

    private static TaskRecord DoneTask(TaskTracker tracker, string text, string? note)
    {
        var task = tracker.AddTask(text);
        tracker.UpdateTask(task, TaskStatus.Done, "python");
        task.HandoffNote = note;
        return task;
    }

    [Fact]
    public async Task A_dependent_task_hears_its_dependencys_note()
    {
        var tracker = new TaskTracker();
        DoneTask(tracker, "[api-1] Users API", ApiNote);
        var ui = tracker.AddTask("[api-2] Users page (depends on: api-1)");

        var kobold = await NewDrake(tracker).SummonKoboldAsync(ui, "python");

        kobold!.SpecificationContext.Should().Contain("Handoff note from [api-1]")
            .And.Contain("GET /api/users returns 200").And.Contain("No paging yet");
    }

    [Fact]
    public async Task A_dependency_in_another_area_is_found_with_its_note()
    {
        // The person's case (2026-12-14): a frontend task waiting on a backend task heard nothing about it
        var backend = new TaskTracker();
        DoneTask(backend, "[api-1] Users API", ApiNote);
        backend.SaveToFile(Path.Combine(_dir, "tasks", "backend-tasks.md"));
        var frontend = new TaskTracker();
        var ui = frontend.AddTask("[ui-1] Users page (depends on: api-1)");

        var kobold = await NewDrake(frontend, "frontend").SummonKoboldAsync(ui, "python");

        kobold!.SpecificationContext.Should().Contain("### [api-1] Users API").And.Contain("GET /api/users returns 200");
    }

    [Fact]
    public async Task A_dependency_of_a_dependency_gives_only_its_interface()
    {
        var tracker = new TaskTracker();
        DoneTask(tracker, "[api-1] Users API", ApiNote);
        DoneTask(tracker, "[api-2] Users client (depends on: api-1)", "## Interface\n- fetchUsers(): Promise<User[]>\n## Choices\n- fetch, no axios");
        var page = tracker.AddTask("[api-3] Users page (depends on: api-2)");

        var kobold = await NewDrake(tracker).SummonKoboldAsync(page, "python");

        var context = kobold!.SpecificationContext!;
        context.Should().Contain("Handoff note from [api-2]").And.Contain("fetchUsers()").And.Contain("fetch, no axios");
        context.Should().Contain("What those tasks build on").And.Contain("[api-1] Users API").And.Contain("GET /api/users returns 200");
        context.Should().NotContain("No paging yet", "only the interface reaches a task further down")
            .And.NotContain("SQLite through users.db");
    }

    [Fact]
    public async Task A_dependency_with_no_note_gives_what_it_gave_before()
    {
        var tracker = new TaskTracker();
        DoneTask(tracker, "[api-1] Users API", null);
        var ui = tracker.AddTask("[api-2] Users page (depends on: api-1)");

        var kobold = await NewDrake(tracker).SummonKoboldAsync(ui, "python");

        kobold!.SpecificationContext.Should().Contain("## Completed Dependencies").And.Contain("### [api-1] Users API")
            .And.NotContain("Handoff note").And.NotContain("What those tasks build on");
    }

    // --- stored and shown ------------------------------------------------------------------------

    [Fact]
    public void The_note_is_stored_in_the_task_table()
    {
        var task = new TaskRecord { Task = "[api-1] Users API", HandoffNote = ApiNote };

        var entity = EntityMapper.ToEntity(task);
        EntityMapper.ToTaskRecord(entity).HandoffNote.Should().Be(ApiNote);

        task.HandoffNote = "## Interface\n- changed";
        EntityMapper.UpdateEntity(entity, task);
        entity.HandoffNote.Should().Be("## Interface\n- changed");
    }
}
