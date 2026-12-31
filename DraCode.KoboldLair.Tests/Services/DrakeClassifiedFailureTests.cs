using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Drake carries a failed model call's classification to the task (TASK-129): from the Kobold that failed, and through
/// the write-ahead log when a crash is recovered, so the category never falls back to reading the error's words.
/// </summary>
public class DrakeClassifiedFailureTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _taskFile = null!;
    private KoboldFactory _kobolds = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"kl-drake-failure-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        _taskFile = Path.Combine(_dir, "tasks", "backend-tasks.md");
        var projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await projects.InitializeAsync();
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" },
                    Configuration = new()
                }
            }
        };
        _kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, config);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    // "503" in the words would read transient; the provider says out of credit, which is not retried
    private static readonly LlmFailure OutOfCredit = new(LlmFailureKind.Billing, 402);
    private const string Words = "LLM error: 503 service unavailable while billing";

    [Fact]
    public async Task A_Kobold_failed_by_its_provider_sets_the_tasks_category_from_the_classification()
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Build the store");
        task.Status = TaskStatus.Working;
        var drake = new Drake(_kobolds, tracker, _taskFile, "ollama", projectId: "proj-failure");

        var kobold = new Kobold(new CodingAgent(new FailingProvider(LlmResponse.Error(Words, OutOfCredit)),
            new AgentOptions { WorkingDirectory = _dir, Verbose = false }), "coding");
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, "proj-failure");
        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2);

        await drake.SyncTaskFromKoboldAsync(kobold);

        task.Status.Should().Be(TaskStatus.Failed);
        task.ErrorCategory.Should().Be("Permanent");
    }

    [Fact]
    public async Task A_crash_replay_sets_the_category_from_the_logged_classification()
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Build the store");
        task.Status = TaskStatus.Working;
        using (var wal = new TaskStateWal(_taskFile))
            await wal.AppendAsync(new WalEntry(DateTime.UtcNow, task.Id, "Working", "Failed", "coding", Words, OutOfCredit));

        _ = new Drake(_kobolds, tracker, _taskFile, "ollama", projectId: "proj-failure"); // replays the log

        task.Status.Should().Be(TaskStatus.Failed);
        task.ErrorCategory.Should().Be("Permanent");
    }

    private sealed class FailingProvider(LlmResponse response) : ILlmProvider
    {
        public string Name => "failing";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => Task.FromResult(response);

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
