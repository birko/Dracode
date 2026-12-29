using Birko.VersionControl.Git;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A reset clears what KoboldLair generated, in its own folder for the project, and never a file of an imported
/// project's repository (TASK-342). What a person wrote stays: the specification, its features and their decisions
/// (TASK-375).
/// </summary>
public class ProjectResetTests : IAsyncLifetime
{
    /// <summary>What a reset clears, by the names a person's repository may well use too.</summary>
    private static readonly string[] Generated =
    [
        "wyrm-recommendation.json", "analysis.md", "analysis.json", "tasks/backend-tasks.md", "kobold-plans/plan-index.json",
        "planning-context.json", "notifications.json", "workspace/app.py",
        ".worktrees/feature-x/app.py", "dragon-history.json",
    ];

    private string _dir = null!;
    private string _projectsPath = null!;
    private SqlProjectRepository _projects = null!;
    private ProjectService _service = null!;
    private SqlTaskRepository _tasks = null!;
    private SqlPlanRepository _plans = null!;
    private SqlPendingDecisionRepository _decisions = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_reset_{Guid.NewGuid():N}");
        _projectsPath = Path.Combine(_dir, "projects");
        Directory.CreateDirectory(_projectsPath);
        _projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _projects.InitializeAsync();
        _tasks = new SqlTaskRepository(Path.Combine(_dir, "koboldlair.db"));
        await _tasks.InitializeAsync();
        _plans = new SqlPlanRepository(Path.Combine(_dir, "koboldlair.db"));
        await _plans.InitializeAsync();
        _decisions = new SqlPendingDecisionRepository(Path.Combine(_dir, "koboldlair.db"));
        await _decisions.InitializeAsync();
        var config = new KoboldLairConfiguration { ProjectsPath = _projectsPath };
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _service = new ProjectService(_projects, new WyvernFactory(providers, _projects, config),
            NullLogger<ProjectService>.Instance, new GitService(), config, taskRepository: _tasks, planRepository: _plans)
        { Decisions = _decisions };
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private static void Write(string folder, params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(folder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"{file} of {folder}");
        }
    }

    private static Dictionary<string, string> Contents(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'), File.ReadAllText);

    private Project Import(string name, string source)
    {
        Directory.CreateDirectory(source);
        var project = _projects.GetById(_service.RegisterExistingProject(name, source, "owner")!)!;
        project.Status = ProjectStatus.Analyzed;
        _projects.Update(project);
        return project;
    }

    [Fact]
    public async Task Resetting_an_imported_project_leaves_its_repository_as_it_was_and_clears_KoboldLairs_folder()
    {
        var source = Path.Combine(_dir, "my-app");
        Write(source, [.. Generated, "src/main.py", "specification.features.json"]);
        var project = Import("my-app", source);
        Write(project.Paths.Output, [.. Generated, "specification.md"]);
        var before = Contents(source);

        var (success, message) = await _service.ResetProjectAsync(project.Id);

        success.Should().BeTrue(message);
        Contents(source).Should().BeEquivalentTo(before, "the repository is the person's");
        Generated.Where(f => File.Exists(Path.Combine(project.Paths.Output, f))).Should().BeEmpty("those are KoboldLair's");
        File.Exists(Path.Combine(project.Paths.Output, "specification.md")).Should().BeTrue("a reset keeps the specification");
        _projects.GetById(project.Id)!.Status.Should().Be(ProjectStatus.New);
        message.Should().Contain("was not touched");
    }

    [Fact]
    public async Task An_imported_project_whose_repository_is_gone_still_clears_only_KoboldLairs_folder()
    {
        var source = Path.Combine(_dir, "moved-app");
        var project = Import("moved-app", source);
        Write(project.Paths.Output, Generated);
        Directory.Delete(source);

        (await _service.ResetProjectAsync(project.Id)).Success.Should().BeTrue();

        Contents(project.Paths.Output).Keys.Should().NotContain(Generated);
        Directory.Exists(source).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("workspace")]
    public async Task A_repository_inside_KoboldLairs_own_folder_for_it_is_not_reset(string below)
    {
        var folder = Path.Combine(_projectsPath, "in-place");
        var source = Path.Combine(folder, below);
        Write(source, Generated);
        var project = Import("in-place", source);
        Path.GetFullPath(project.Paths.Output).Should().Be(Path.GetFullPath(folder), "the case under test: one folder for both");
        var before = Contents(folder);

        var (success, message) = await _service.ResetProjectAsync(project.Id);

        success.Should().BeFalse();
        message.Should().Contain("repository");
        Contents(folder).Should().BeEquivalentTo(before);
        _projects.GetById(project.Id)!.Status.Should().Be(ProjectStatus.Analyzed, "a refused reset changes nothing");
    }

    [Fact]
    public async Task A_projects_folder_inside_the_imported_repository_is_still_cleared()
    {
        var project = Import("host-app", _dir); // the repository that holds KoboldLair's projects path
        Write(_dir, "tasks/mine.md", "analysis.md");
        Write(project.Paths.Output, Generated);

        (await _service.ResetProjectAsync(project.Id)).Success.Should().BeTrue();

        File.Exists(Path.Combine(_dir, "tasks", "mine.md")).Should().BeTrue();
        File.Exists(Path.Combine(_dir, "analysis.md")).Should().BeTrue();
        Contents(project.Paths.Output).Keys.Should().NotContain(Generated);
    }

    /// <summary>A project KoboldLair created, with these features saved beside its specification.</summary>
    private async Task<Project> Created(string name, params Feature[] features)
    {
        var folder = Path.Combine(_projectsPath, name);
        Write(folder, "specification.md");
        var path = Path.Combine(folder, "specification.md");
        await SpecificationService.PersistFeaturesAsync(new Specification
        {
            Name = name, FilePath = path, ProjectFolder = folder, Version = 4, ContentHash = "h", Id = "spec-1", IdStored = true,
            LifecycleLayer = true, Features = [.. features]
        });
        return _service.RegisterProject(name, path, "owner");
    }

    [Fact]
    public async Task A_reset_keeps_the_features_and_their_decisions_to_be_built_again()
    {
        var project = await Created("shop",
            new Feature
            {
                Id = "f-done", Name = "Cart", Status = FeatureStatus.Completed, TaskIds = ["api-1"], GitBranch = "feature/f-done-cart",
                Decisions = [new FeatureDecision { Id = "D1", Text = "No guest checkout", State = FeatureDecisionState.Approved, Reason = "less fraud" }]
            },
            new Feature { Id = "f-started", Name = "Search", Status = FeatureStatus.InProgress },
            new Feature { Id = "f-planned", Name = "Mail", Status = FeatureStatus.AssignedToWyvern },
            new Feature { Id = "f-draft", Name = "Gifts", Status = FeatureStatus.Draft });

        var (success, message) = await _service.ResetProjectAsync(project.Id);

        success.Should().BeTrue(message);
        message.Should().Contain("4 feature(s) and their decisions");
        var spec = new Specification();
        await SpecificationService.LoadFeaturesAsync(spec, Path.Combine(_projectsPath, "shop"));
        spec.Features.Select(f => (f.Id, f.Status)).Should().Equal(("f-done", FeatureStatus.Ready),
            ("f-started", FeatureStatus.Ready), ("f-planned", FeatureStatus.Ready), ("f-draft", FeatureStatus.Draft));
        var cart = spec.Features[0];
        cart.TaskIds.Should().BeEmpty();
        cart.GitBranch.Should().BeNull();
        cart.Decisions.Should().ContainSingle().Which.Reason.Should().Be("less fraud");
        (spec.Id, spec.Version, spec.LifecycleLayer).Should().Be(("spec-1", 4, true));
    }

    [Fact]
    public async Task A_features_file_that_does_not_parse_refuses_the_reset_and_nothing_changes()
    {
        var project = await Created("shop");
        var folder = Path.Combine(_projectsPath, "shop");
        Write(folder, "specification.features.json", "analysis.json");
        var before = Contents(folder);

        var (success, message) = await _service.ResetProjectAsync(project.Id);

        success.Should().BeFalse();
        message.Should().Contain("specification.features.json");
        Contents(folder).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_reset_removes_the_projects_tasks_plans_and_their_decisions_from_the_database_and_no_other_projects()
    {
        var project = await Created("shop");
        var other = await Created("tea");
        async Task<string> Seed(Project p)
        {
            var id = await _tasks.AddTaskAsync(p.Id, "api", new TaskRecord { Task = "[api-1] cart", Status = DraCode.KoboldLair.Models.Tasks.TaskStatus.Failed });
            await _plans.SavePlanAsync(new DraCode.KoboldLair.Models.Agents.KoboldImplementationPlan { ProjectId = p.Id, TaskId = id, TaskDescription = "cart" });
            foreach (var task in new[] { id, "" }) // one of the task, one of the whole project
                await _decisions.CreateAsync(new PendingDecision
                {
                    Id = $"{p.Name}-{(task == "" ? "project" : "task")}", ProjectId = p.Id, TaskId = task, Source = PendingDecisionSource.AskHuman,
                    Question = new AskHumanQuestion("Which database?", ["SQLite", "Postgres"], false, "ctx").ToJson()
                });
            return id;
        }
        await Seed(project);
        await Seed(other);

        (await _service.ResetProjectAsync(project.Id)).Message.Should().Contain("1 task(s) in the database");

        (await _tasks.GetByProjectAsync(project.Id)).Should().BeEmpty("the board reads them");
        (await _plans.GetPlansForProjectAsync(project.Id)).Should().BeEmpty();
        (await _decisions.GetByIdAsync("shop-task")).Should().BeNull("its task is gone");
        (await _decisions.GetByIdAsync("shop-project")).Should().NotBeNull("the next analysis hears it");
        (await _tasks.GetByProjectAsync(other.Id)).Should().ContainSingle();
        (await _plans.GetPlansForProjectAsync(other.Id)).Should().ContainSingle();
        (await _decisions.GetByIdAsync("tea-task")).Should().NotBeNull();
    }

    [Fact]
    public async Task A_feature_built_again_gets_a_branch_of_its_own_not_the_old_builds()
    {
        var git = new GitService(ProjectGit.ServerOptions());
        var repository = Path.Combine(_dir, "repo");
        Write(repository, "readme.md");
        await git.InitRepositoryAsync(repository);
        await git.StageAllAsync(repository);
        await git.CommitChangesAsync(repository, "first");
        var options = new Birko.AI.AgentOptions { Verbose = false };
        var wyvern = new DraCode.KoboldLair.Orchestrators.Wyvern("shop", "", new DraCode.KoboldLair.Agents.WyvernAgent(
            new Birko.AI.Providers.OllamaProvider(), options), "none", [], options, repository, gitService: git);
        var feature = new Feature { Id = "f1", Name = "Cart" };

        await wyvern.AssignFeaturesAsync([feature]);
        feature.GitBranch.Should().Be("feature/f1-cart");
        await wyvern.AssignFeaturesAsync([feature]);
        feature.GitBranch.Should().Be("feature/f1-cart", "it keeps its own branch");

        feature.GitBranch = null; // as a reset leaves it
        await wyvern.AssignFeaturesAsync([feature]);
        feature.GitBranch.Should().Be("feature/f1-cart-2");
        (await git.BranchExistsAsync(repository, "feature/f1-cart")).Should().BeTrue("the earlier work is not deleted");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resetting_a_created_project_clears_its_generated_files_and_keeps_the_specification(bool keepHistory)
    {
        var folder = Path.Combine(_projectsPath, "shop");
        Write(folder, [.. Generated, "specification.md"]);
        var project = _service.RegisterProject("shop", Path.Combine(folder, "specification.md"), "owner");

        var (success, message) = await _service.ResetProjectAsync(project.Id, keepHistory);

        success.Should().BeTrue(message);
        var left = Contents(folder).Keys;
        left.Should().Contain("specification.md");
        left.Should().NotContain(Generated.Where(f => !keepHistory || f != "dragon-history.json"));
        left.Contains("dragon-history.json").Should().Be(keepHistory);
        message.Should().NotContain("was not touched");
    }
}
