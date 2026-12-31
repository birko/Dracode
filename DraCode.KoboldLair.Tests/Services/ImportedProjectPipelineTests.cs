using System.Diagnostics;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// An imported project in one server run (TASK-355): imported, specified, approved, analysed and executed, its feature
/// built on a branch of its own repository. Its agents used to stay off until the next start, and its branches were made
/// in KoboldLair's folder, where nothing looks for them, so its tasks worked on the person's checked-out branch.
/// </summary>
public class ImportedProjectPipelineTests : IAsyncLifetime
{
    private const string FeatureId = "feat-hello";
    private const string Analysis =
        "{\"projectName\":\"imported\",\"structure\":{\"architectureNotes\":\"one script\"},\"requirementsCoverage\":{\"hello\":\"cli-1\"}," +
        "\"areas\":[{\"name\":\"cli\",\"tasks\":[{\"id\":\"cli-1\",\"name\":\"hello\",\"description\":\"Write hello.py\"," +
        "\"agentType\":\"python\",\"featureId\":\"" + FeatureId + "\"}]}]}";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_imported_{Guid.NewGuid():N}");
    private string Repository => Path.Combine(_dir, "person", "repo");
    private readonly GitService _git = new(ProjectGit.ServerOptions());
    private SqlProjectRepository _repo = null!;
    private ProjectService _projects = null!;
    private DrakeFactory _drakes = null!;
    private string? _id;

    private Project Project => _repo.GetById(_id!)!;

    private sealed class ScriptedProvider(Func<int, LlmResponse> script) : ILlmProvider
    {
        private int _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => Task.FromResult(script(Interlocked.Increment(ref _calls)));

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Analyses(ProjectService projects)
        : WyvernProcessingService(NullLogger<WyvernProcessingService>.Instance, projects)
    {
        public async Task RunAsync() { await ExecuteCycleAsync(CancellationToken.None); await WhenIdleAsync(); }
    }

    private sealed class Runs(ProjectService projects, DrakeFactory drakes)
        : DrakeExecutionService(NullLogger<DrakeExecutionService>.Instance, projects, drakes)
    {
        public async Task RunAsync() { await ExecuteCycleAsync(CancellationToken.None); await WhenIdleAsync(); }
    }

    private static LlmResponse Say(string text) =>
        new() { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = text }] };

    private static LlmResponse Call(string tool, string input) =>
        new() { StopReason = "tool_use", Content = [ContentBlock.ToolUse(Guid.NewGuid().ToString("N"), tool, input)] };

    /// <summary>Plans one step, and has each Kobold write hello.py in its own folder and finish the step.</summary>
    private static ILlmProvider? Model(string provider, string agentType) => new ScriptedProvider(agentType == "kobold-planner"
        ? _ => Call("create_implementation_plan",
            """{"steps":[{"title":"Write it","description":"Write hello.py","files_to_create":["hello.py"],"files_to_modify":[]}]}""")
        : call => call switch
        {
            1 => Call("write_file", """{"file_path":"hello.py","content":"print('Hello')\n"}"""),
            2 => Call("update_plan_step", """{"step_index":1,"status":"completed","output":"hello.py"}"""),
            _ => Say("Done.")
        });

    public Task InitializeAsync() => Task.CompletedTask;

    private async Task StartServerAsync(string executionMode = "multi-step")
    {
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = Path.Combine(_dir, "projects"),
            DefaultProvider = "ollama",
            Planning = new() { ExecutionMode = executionMode, HandoffNotes = false },
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new()
                }
            }
        };
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _drakes = new DrakeFactory(new KoboldFactory(_repo, NullLoggerFactory.Instance, config), providers, config,
            NullLoggerFactory.Instance, _git, _repo);
        _projects = new ProjectService(_repo, new WyvernFactory(providers, _repo, config, gitService: _git)
            { AnalyzerProviderOverride = () => new ScriptedProvider(_ => Say(Analysis)) },
            NullLogger<ProjectService>.Instance, _git, config, _drakes);
    }

    public Task DisposeAsync()
    {
        if (_id != null)
            _drakes.RemoveAllDrakesForProject(_id);
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch { }
        return Task.CompletedTask;
    }

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, $"git {string.Join(' ', args)}: {error.Result}");
        return output.Trim();
    }

    /// <summary>The person's repository, its source in <paramref name="folder"/>, holding <paramref name="files"/>.</summary>
    private string PersonsSource(string folder, params (string Path, string Text)[] files)
    {
        var source = Path.GetFullPath(Path.Combine(Repository, folder));
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "README.md"), "# theirs");
        foreach (var (path, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source, path))!);
            File.WriteAllText(Path.Combine(source, path), text);
        }
        Git(Repository, "init", "-b", "main");
        Git(Repository, "add", "-A");
        Git(Repository, "-c", "user.name=P", "-c", "user.email=p@example.test", "commit", "-m", "theirs");
        return source;
    }

    /// <summary>Import, specification with one feature, approval and Wyvern's analysis, with no restart between.</summary>
    private async Task ImportAndAnalyseAsync(string source)
    {
        _id = _projects.RegisterExistingProject("imported", source, "owner");
        var specification = Path.Combine(Project.Paths.Output, "specification.md");
        await File.WriteAllTextAsync(specification, "# imported\n\nA script hello.py that prints Hello.");
        _projects.UpdateSpecificationPath(_id!, specification).Should().BeTrue();
        var spec = (await ProjectService.LoadSpecificationForAnalysisAsync(Project))!;
        spec.Features.Add(new Feature { Id = FeatureId, Name = "Hello", Description = "Print Hello", Status = FeatureStatus.Ready });
        await SpecificationService.PersistFeaturesAsync(spec);
        (await _projects.ApproveProjectAsync(_id!)).Should().BeTrue();
        await _projects.AssignWyvernAsync(_id!);

        await new Analyses(_projects).RunAsync();

        Project.Status.Should().Be(ProjectStatus.Analyzed, "Wyvern is on from the import, not from the next start");
    }

    private async Task<string?> FeatureBranchAsync() =>
        (await ProjectService.LoadSpecificationForAnalysisAsync(Project))!.Features.Single().GitBranch;

    [Theory]
    [InlineData(".", "multi-step")]
    [InlineData("apps/cli", "multi-step")]
    [InlineData("apps/cli", "parallel")]
    public async Task An_imported_project_is_built_on_a_branch_of_its_own_repository_in_one_server_run(string folder, string mode)
    {
        var source = PersonsSource(folder);
        var theirs = Git(Repository, "rev-parse", "HEAD");
        await StartServerAsync(mode);
        await ImportAndAnalyseAsync(source);

        var branch = await FeatureBranchAsync();
        branch.Should().NotBeNullOrEmpty();
        (await _git.BranchExistsAsync(source, branch!)).Should().BeTrue("its worktrees, the Git tab and merges look there");
        (await _git.BranchExistsAsync(Project.Paths.Output, branch!)).Should().BeFalse();

        using (KoboldLairAgentFactory.UseProviders(Model))
            await new Runs(_projects, _drakes).RunAsync();

        foreach (var drake in _drakes.GetAllDrakes())
            await drake.FlushAndCloseAsync(); // a save may still be in its debounce
        var tracker = new TaskTracker();
        tracker.LoadFromFile(Project.Paths.TaskFiles["cli"]);
        tracker.GetAllTasks().Single().Status.Should().Be(TaskStatus.Done, tracker.GetAllTasks().Single().ErrorMessage);
        var file = folder == "." ? "hello.py" : $"{folder}/hello.py";
        Git(Repository, "diff", "--name-only", $"main...{branch}").Should().Be(file, "the feature's work is on its branch, beside the code");
        Git(Repository, "rev-parse", "HEAD").Should().Be(theirs, "nothing is committed on the person's branch");
        Git(Repository, "status", "--porcelain").Should().BeEmpty("nor left in their working tree");
        Git(Repository, "worktree", "list", "--porcelain").Split('\n').Count(l => l.StartsWith("worktree ")).Should()
            .Be(1, "the run gave its worktree back, a parallel plan's too (TASK-395)");
    }

    [Theory]
    [InlineData("../../../shared/Shared.csproj", false)]
    [InlineData("../shared/Shared.csproj", true)]
    public async Task Only_a_project_whose_code_stays_in_its_repository_gets_branches(string reference, bool branches)
    {
        // A worktree sits deeper than the source, so a reference leaving the repository would not resolve in it
        var project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>";
        var source = PersonsSource("apps/cli",
            ("cli.csproj", $"{project}<ItemGroup><ProjectReference Include=\"{reference}\" /></ItemGroup></Project>"));
        var shared = Path.GetFullPath(Path.Combine(source, reference));
        Directory.CreateDirectory(Path.GetDirectoryName(shared)!);
        await File.WriteAllTextAsync(shared, project + "</Project>");
        await StartServerAsync();

        await ImportAndAnalyseAsync(source);

        Project.ExternalProjectReferences.Should().ContainSingle();
        (await FeatureBranchAsync() != null).Should().Be(branches);
        Git(Repository, "branch", "--format=%(refname:short)").Split('\n').Should().HaveCount(branches ? 2 : 1);
    }

    [Fact]
    public async Task Worktrees_are_never_taken_into_a_commit_of_the_repository_they_belong_to()
    {
        var source = PersonsSource(".");
        await _git.CreateBranchAsync(source, "feature/f1-hello");

        var worktree = (await _git.TryCreateWorktreeAsync(source, "feature/f1-hello"))!;

        Directory.Exists(worktree).Should().BeTrue();
        Git(Repository, "status", "--porcelain").Should().BeEmpty();
        Git(worktree, "status", "--porcelain").Should().BeEmpty();
    }

    [Fact]
    public async Task Orphan_recovery_checks_the_work_in_the_features_worktree()
    {
        var source = PersonsSource("apps/cli");
        await StartServerAsync();
        await ImportAndAnalyseAsync(source);
        var drake = _drakes.CreateDrake(Project.Paths.TaskFiles["cli"], "imported:cli", specificationPath: Project.Paths.Specification, projectId: _id);
        var task = drake.GetAllTasks().Single();
        var worktree = (await drake._worktrees.SetupFeatureBranchWorktreeAsync(task)).WorktreePath!;

        drake._worktrees.CodeFolderOrProjects(worktree).Should().Be(Path.Combine(worktree, "apps", "cli"));
        drake._worktrees.CodeFolderOrProjects(null).Should().Be(source);

        // Wyrm's Critical steps run there too (TASK-357): only the source's folder has the README
        if (VerificationShell.Describe().StartsWith("powershell", StringComparison.OrdinalIgnoreCase)) return;
        typeof(DraCode.KoboldLair.Orchestrators.Drake).GetField("_wyrmRecommendation",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(drake, new DraCode.KoboldLair.Models.Agents.WyrmRecommendation
            {
                VerificationSteps = [new() { CheckType = "build", Command = "ls | grep -q README", Priority = "Critical",
                    SuccessCriteria = "exit_code_0", TimeoutSeconds = 60, Description = "Build" }]
            });
        (await drake._completion.PostTaskVerificationFailuresAsync(null, task, worktree)).Should().BeEmpty();
    }
}
