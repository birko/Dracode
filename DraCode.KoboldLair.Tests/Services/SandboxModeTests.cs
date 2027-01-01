using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A project's sandbox mode is enforced (TASK-246): granted external paths reach its Kobolds only in <c>relaxed</c>; a
/// grant to a project in <c>workspace</c> mode moves it to <c>relaxed</c> and says so; and a project that was granted paths
/// while the mode did nothing moves to <c>relaxed</c> once, so it keeps what it had.
/// </summary>
public class SandboxModeTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _granted = null!;
    private SqlProjectRepository _repo = null!;
    private KoboldFactory _kobolds = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_sandboxmode_{Guid.NewGuid():N}");
        _granted = Path.Combine(_dir, "shared-assets");
        Directory.CreateDirectory(_granted);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
        _kobolds = new KoboldFactory(_repo, NullLoggerFactory.Instance, new KoboldLairConfiguration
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

    private async Task<Project> ProjectIn(string mode, params string[] granted)
    {
        var project = new Project { Name = $"p-{Guid.NewGuid():N}"[..10], OwnerId = "o" };
        project.Security.SandboxMode = mode;
        project.Security.AllowedExternalPaths.AddRange(granted);
        await _repo.AddAsync(project);
        return project;
    }

    private Drake DrakeFor(Project project) =>
        new(_kobolds, new TaskTracker(), Path.Combine(_dir, "tasks", "a-tasks.md"), "ollama", projectId: project.Id,
            projectRepository: _repo);

    [Theory]
    [InlineData("relaxed", true)]
    [InlineData("workspace", false)]
    [InlineData("strict", false)]
    [InlineData("WORKSPACE", false)]
    [InlineData("nonsense", false)]
    public async Task Granted_paths_reach_the_projects_Kobolds_only_in_relaxed_mode(string mode, bool given)
    {
        var project = await ProjectIn(mode, _granted);

        var paths = DrakeFor(project).GrantedPathsFor(project.Id);

        if (given) paths.Should().Equal(_granted);
        else paths.Should().BeEmpty();
    }

    [Theory]
    [InlineData("workspace", true, true)]
    [InlineData("relaxed", true, true)]
    [InlineData("strict", false, false)]
    public void The_modes_say_what_they_allow(string mode, bool network, bool _)
    {
        SandboxModes.AllowsNetwork(mode).Should().Be(network);
        SandboxModes.Normalize(mode).Should().Be(mode);
    }

    [Theory]
    [InlineData("workspace", true, false)]
    [InlineData("relaxed", true, true)]
    [InlineData("strict", false, false)]
    public async Task A_projects_commands_get_its_folder_its_mode_s_network_and_grants(string mode, bool network, bool granted)
    {
        // TASK-245: the sandbox Drake hands each Kobold (Kobold.Agent.CommandSandbox) comes from the stored project
        var project = await ProjectIn(mode, _granted);
        project.Paths.Output = Path.Combine(_dir, "shop");
        await _repo.UpdateAsync(project);

        var sandbox = DrakeFor(project).CommandSandboxFor(project.Id);

        sandbox.WritablePaths[0].Should().Be(Path.GetFullPath(Path.Combine(_dir, "shop")));
        sandbox.WritablePaths.Contains(Path.GetFullPath(_granted)).Should().Be(granted);
        var prepared = sandbox.Prepare(new Birko.Helpers.ProcessRunRequest("x", []) { RawArguments = "", WorkingDirectory = _dir });
        prepared.InheritEnvironment.Should().BeFalse();
        if (Birko.AI.Tools.BubblewrapSandbox.IsAvailable())
            (prepared.RawArguments ?? "").Contains("--unshare-net").Should().Be(!network);
        SandboxModes.AllowsNetwork(mode).Should().Be(network);
    }

    [Fact]
    public async Task A_summoned_Kobold_runs_its_commands_in_the_projects_sandbox()
    {
        var project = await ProjectIn("workspace");
        project.Paths.Output = Path.Combine(_dir, "shop");
        await _repo.UpdateAsync(project);
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[t-1] Print hello");
        task.ProjectId = project.Id;
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "shop", "tasks", "a-tasks.md"), "ollama", projectId: project.Id,
            projectRepository: _repo);

        var kobold = await drake.SummonKoboldAsync(task, "python");

        kobold.Should().NotBeNull();
        var sandbox = kobold!.Agent.CommandSandbox.Should().BeOfType<DraCode.KoboldLair.Services.ProjectCommandSandbox>().Subject;
        sandbox.WritablePaths[0].Should().Be(Path.GetFullPath(Path.Combine(_dir, "shop")));
    }

    [Fact]
    public async Task Granting_a_path_in_workspace_mode_moves_the_project_to_relaxed_and_says_so()
    {
        var project = await ProjectIn("workspace");
        var tool = new ExternalPathTool(_repo.GetAllowedExternalPaths, _repo.AddAllowedExternalPathAsync,
            _repo.RemoveAllowedExternalPathAsync, () => [(project.Id, project.Name)], _repo.GetSandboxMode);

        var reply = await tool.ExecuteAsync(".", new Dictionary<string, object>
        {
            ["action"] = "add", ["project"] = project.Name, ["path"] = _granted
        });

        _repo.GetSandboxMode(project.Id).Should().Be("relaxed");
        reply.Should().Contain("was 'workspace'").And.Contain("now 'relaxed'");
    }

    private Task<string> ManagePaths(Project project, string action, string? path = null)
    {
        var tool = new ExternalPathTool(_repo.GetAllowedExternalPaths, _repo.AddAllowedExternalPathAsync,
            _repo.RemoveAllowedExternalPathAsync, () => [(project.Id, project.Name)], _repo.GetSandboxMode);
        var input = new Dictionary<string, object> { ["action"] = action, ["project"] = project.Name };
        if (path != null)
            input["path"] = path;
        return tool.ExecuteAsync(".", input);
    }

    [Theory]
    [InlineData("strict", false)]
    [InlineData("relaxed", true)]
    public async Task A_grant_is_said_to_open_the_path_only_where_the_mode_does(string mode, bool open)
    {
        var project = await ProjectIn(mode);

        foreach (var reply in new[] { await ManagePaths(project, "add", _granted), await ManagePaths(project, "list") })
        {
            reply.Should().Contain(_granted);
            if (open)
                reply.Should().Contain("can").And.Contain("read/write").And.NotContain("until");
            else
                reply.Should().Contain("'strict'").And.Contain("cannot read or write there until the mode is 'relaxed'").And.NotContain("read/write");
        }
        _repo.GetAllowedExternalPaths(project.Id).Should().Equal(_granted);
    }

    [Fact]
    public async Task A_path_that_does_not_exist_is_refused_rather_than_promised()
    {
        var project = await ProjectIn("workspace");

        var reply = await ManagePaths(project, "add", Path.Combine(_dir, "not-yet"));

        reply.Should().StartWith("Error").And.Contain("Create it first").And.NotContain("will be allowed");
        _repo.GetAllowedExternalPaths(project.Id).Should().BeEmpty();
        _repo.GetSandboxMode(project.Id).Should().Be("workspace");
        (await ManagePaths(project, "add", "not-yet")).Should().StartWith("Error").And.Contain("absolute");
    }

    [Theory]
    [InlineData("workspace", false)]
    [InlineData("strict", false)]
    [InlineData("relaxed", true)]
    public void An_imported_projects_source_is_open_in_every_mode_and_its_grants_only_in_relaxed(string mode, bool grants)
    {
        var project = new Project { Name = "imported", Metadata = { ["IsExistingProject"] = "true", ["SourcePath"] = _dir } };
        project.Security.SandboxMode = mode;
        project.Security.AllowedExternalPaths.Add(_granted);

        SandboxModes.OutsideFolders(project).Should().Equal(grants ? [_dir, _granted] : [_dir]);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_path_is_revoked_with_or_without_a_separator_at_its_end(bool stored, bool asked)
    {
        var separator = Path.DirectorySeparatorChar.ToString();
        var project = await ProjectIn("relaxed", _granted + (stored ? separator : ""));

        (await _repo.RemoveAllowedExternalPathAsync(project.Id, _granted + (asked ? separator : ""))).Should().BeTrue();

        _repo.GetAllowedExternalPaths(project.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task Granting_a_path_in_strict_mode_leaves_the_mode_alone()
    {
        var project = await ProjectIn("strict");

        await _repo.AddAllowedExternalPathAsync(project.Id, _granted);

        _repo.GetSandboxMode(project.Id).Should().Be("strict", "strict is a choice; the grant waits until it is relaxed");
    }

    [Fact]
    public void A_project_granted_paths_in_workspace_mode_moves_to_relaxed_and_one_without_stays()
    {
        var granting = new SecurityConfig { SandboxMode = "workspace", AllowedExternalPaths = [_granted] };
        var plain = new SecurityConfig { SandboxMode = "workspace" };
        var strict = new SecurityConfig { SandboxMode = "strict", AllowedExternalPaths = [_granted] };

        SandboxModes.RelaxForGrantedPaths(granting).Should().BeTrue();
        granting.SandboxMode.Should().Be("relaxed");
        SandboxModes.RelaxForGrantedPaths(plain).Should().BeFalse();
        plain.SandboxMode.Should().Be("workspace");
        SandboxModes.RelaxForGrantedPaths(strict).Should().BeFalse();
    }
}
