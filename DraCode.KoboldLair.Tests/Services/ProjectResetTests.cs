using Birko.VersionControl.Git;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A reset clears what KoboldLair generated, in its own folder for the project, and never a file of an imported
/// project's repository (TASK-342).
/// </summary>
public class ProjectResetTests : IAsyncLifetime
{
    /// <summary>What a reset clears, by the names a person's repository may well use too.</summary>
    private static readonly string[] Generated =
    [
        "wyrm-recommendation.json", "analysis.md", "analysis.json", "tasks/backend-tasks.md", "kobold-plans/plan-index.json",
        "planning-context.json", "notifications.json", "specification.features.json", "workspace/app.py",
        ".worktrees/feature-x/app.py", "dragon-history.json",
    ];

    private string _dir = null!;
    private string _projectsPath = null!;
    private SqlProjectRepository _projects = null!;
    private ProjectService _service = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_reset_{Guid.NewGuid():N}");
        _projectsPath = Path.Combine(_dir, "projects");
        Directory.CreateDirectory(_projectsPath);
        _projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _projects.InitializeAsync();
        var config = new KoboldLairConfiguration { ProjectsPath = _projectsPath };
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _service = new ProjectService(_projects, new WyvernFactory(providers, _projects, config),
            NullLogger<ProjectService>.Instance, new GitService(), config);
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
        Write(source, [.. Generated, "src/main.py"]);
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
