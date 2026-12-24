using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Server.Models.WebSocket;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Endpoint;

/// <summary>
/// An ad-hoc run's commands run in a sandbox like a project's (TASK-350), through the real handler, git and Kobold with
/// a scripted model: they do not see the server's environment, are refused where a boundary is required and none
/// runs, and leave their HOME and caches in neither the run's commit nor the caller's repository.
/// </summary>
public class AdHocCommandSandboxTests : IAsyncLifetime
{
    private const string Secret = "KL_TASK350_SECRET";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kl-adhoc-cmd-{Guid.NewGuid():N}"[..24]);
    private SqlProjectRepository _repo = null!;
    private string Cwd => Path.Combine(_dir, "repo");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Cwd);
        File.WriteAllText(Path.Combine(Cwd, "main.py"), "print(1)");
        Environment.SetEnvironmentVariable(Secret, "do-not-leak");
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable(Secret, null);
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal); // git's objects are read-only
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Task.CompletedTask;
    }

    /// <summary>Asks for one command that prints the environment and writes a file, then ends; keeps what it was told.</summary>
    private sealed class OneCommand : ILlmProvider
    {
        private int _calls;
        public string Heard { get; private set; } = "";
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt, CancellationToken cancellationToken = default)
        {
            Heard = System.Text.Json.JsonSerializer.Serialize(messages.Select(m => m.Content));
            return Task.FromResult(Interlocked.Increment(ref _calls) == 1
                ? new LlmResponse
                {
                    StopReason = "tool_use",
                    Content = [new ContentBlock
                    {
                        Type = "tool_use", Id = "c1", Name = "run_command",
                        Input = new Dictionary<string, object>
                        {
                            ["command_line"] = OperatingSystem.IsWindows() ? "set && echo x> made.txt" : "env && echo x > made.txt",
                        },
                    }],
                }
                : new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Done." }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private async Task<(string Heard, string Worktree)> RunAsync(bool requireSandbox)
    {
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Security = new() { RequireCommandSandbox = requireSandbox },
            Providers = [new ProviderConfig
            {
                Name = "ollama", Type = "ollama", DefaultModel = "m1",
                IsEnabled = true, RequiresApiKey = false, CompatibleAgents = ["all"], Configuration = [],
            }],
        };
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance, Options.Create(config),
            Path.Combine(_dir, "user-settings.json"));
        var handler = new AdHocRunModeHandler(new KoboldFactory(_repo, NullLoggerFactory.Instance, config), new GitService(), providers,
            new RunEvents(), NullLogger<AdHocRunModeHandler>.Instance, Options.Create(config));
        var model = new OneCommand();
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => model);
        var runId = Guid.NewGuid();

        var started = await handler.StartAsync(new KoboldRunRequest { Cwd = Cwd, Prompt = "print it", AgentType = "coding" }, runId,
            new KoboldCaller(null, true, null, null), CancellationToken.None);
        for (var i = 0; i < 600 && handler.GetRun(runId)!.IsActive; i++)
            await Task.Delay(100);

        handler.GetRun(runId)!.IsActive.Should().BeFalse("the run ends");
        return (model.Heard, started.Worktree!);
    }

    [Fact]
    public async Task A_command_sees_none_of_the_servers_environment_and_its_caches_reach_no_commit()
    {
        var (heard, worktree) = await RunAsync(requireSandbox: false);

        heard.Should().Contain("DOTNET_CLI_TELEMETRY_OPTOUT", "the command ran and printed its environment");
        heard.Should().NotContain("do-not-leak").And.NotContain(Secret);

        var git = new GitService();
        File.Exists(Path.Combine(worktree, "made.txt")).Should().BeTrue();
        Directory.Exists(Path.Combine(worktree, ".sandbox")).Should().BeFalse("nothing of it is where the run's commit looks");
        (await git.CommitChangesAsync(worktree, "x")).Should().Be(CommitResult.NoChanges, "the run committed its work");

        // The caller commits everything in their own folder: the caches stay out
        var home = Path.Combine(Cwd, ".koboldlair", ".sandbox", "home");
        File.WriteAllText(Path.Combine(home, "cached.txt"), "x");
        await git.StageAllAsync(Cwd);
        (await git.CommitChangesAsync(Cwd, "mine")).Should().Be(CommitResult.NoChanges);
    }

    [Fact]
    public async Task Where_a_sandbox_is_required_and_none_runs_the_command_is_refused()
    {
        if (BubblewrapSandbox.IsAvailable())
            return; // here the command runs inside bubblewrap; ProjectCommandSandboxTests pins its boundary

        var (heard, worktree) = await RunAsync(requireSandbox: true);

        heard.Should().Contain("RequireCommandSandbox");
        File.Exists(Path.Combine(worktree, "made.txt")).Should().BeFalse();
    }

    [Fact]
    public void Under_bubblewrap_only_the_worktree_and_the_caches_are_writable()
    {
        var worktree = Path.Combine(Cwd, ".koboldlair", ".worktrees", "r-1");

        var sandbox = ProjectCommandSandbox.ForAdHoc(Cwd, worktree, requireBoundary: true, bubblewrapAvailable: () => true);

        sandbox.WritablePaths.Should().BeEquivalentTo(worktree, Path.Combine(Cwd, ".koboldlair", ".sandbox"));
    }
}
