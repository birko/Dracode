using System.Diagnostics;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A new project has a git repository of its own, also when the projects path lies inside another one, such as a server run
/// from its source checkout (TASK-376): its commits and branches used to go to the outer repository. A project already
/// living there is left as it is.
/// </summary>
public class ProjectOwnRepositoryTests : IAsyncLifetime
{
    private string _outer = null!;
    private string _projectsPath = null!;
    private SqlProjectRepository _projects = null!;
    private ProjectService _service = null!;

    public async Task InitializeAsync()
    {
        _outer = Path.Combine(Path.GetTempPath(), $"dracode_outer_{Guid.NewGuid():N}");
        _projectsPath = Path.Combine(_outer, "server", "projects");
        Directory.CreateDirectory(_projectsPath);
        Git(_outer, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(_outer, "code.txt"), "the outer repository's");
        CommitAll(_outer, "outer");

        var database = Path.Combine(_outer, ".git", "koboldlair.db"); // out of the outer repository's status
        _projects = new SqlProjectRepository(database);
        await _projects.InitializeAsync();
        var config = new KoboldLairConfiguration { ProjectsPath = _projectsPath };
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_outer, ".git", "user-settings.json"));
        _service = new ProjectService(_projects, new WyvernFactory(providers, _projects, config),
            NullLogger<ProjectService>.Instance, new GitService(ProjectGit.ServerOptions()), config);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var f in Directory.EnumerateFiles(_outer, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_outer, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_new_projects_commits_go_to_its_own_repository()
    {
        var folder = await _service.CreateProjectFolderAsync("Shop");
        File.WriteAllText(Path.Combine(folder, "specification.md"), "# Shop");
        var project = _service.RegisterProject("Shop", Path.Combine(folder, "specification.md"), "owner");

        (await _service.ApproveProjectAsync(project.Id)).Should().BeTrue();

        Git(folder, "rev-parse", "--show-prefix").Should().BeEmpty("the folder is a repository's top");
        Git(folder, "branch", "--show-current").Should().Be("main");
        Git(folder, "rev-list", "--count", "HEAD").Should().Be("1", "the approval's first commit");
        Git(folder, "ls-files").Should().Contain("specification.md");
        Git(_outer, "rev-list", "--count", "HEAD").Should().Be("1", "the outer repository is not KoboldLair's");
        (await _service.WarnAboutSharedRepositoriesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Making_the_folder_again_keeps_the_projects_repository()
    {
        var folder = await _service.CreateProjectFolderAsync("Shop");
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        CommitAll(folder, "mine");

        (await _service.CreateProjectFolderAsync("Shop")).Should().Be(folder);

        Git(folder, "log", "--format=%s").Should().Be("mine");
    }

    [Theory]
    [InlineData(true)]  // its files are committed in the outer repository
    [InlineData(false)] // nothing is committed yet, but its feature branches would be there
    public async Task A_project_already_living_in_the_outer_repository_stays_there_with_a_warning(bool committed)
    {
        var folder = Path.Combine(_projectsPath, "old");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "specification.md"), "# Old");
        if (committed)
            CommitAll(_outer, "old");
        else
            _service.RegisterProject("old", Path.Combine(folder, "specification.md"), "owner");

        await _service.CreateProjectFolderAsync("old");

        Directory.Exists(Path.Combine(folder, ".git")).Should().BeFalse("a new repository would lose its history and branches");
        if (!committed)
            (await _service.WarnAboutSharedRepositoriesAsync()).Should().Equal("old");
    }

    [Fact]
    public async Task An_imported_project_in_a_repositorys_subfolder_is_no_warning()
    {
        var source = Path.Combine(_outer, "app");
        Directory.CreateDirectory(source);
        var id = _service.RegisterExistingProject("app", source, "owner")!;
        // As imported before this fix: KoboldLair's own folder for it has no repository either
        Directory.Move(Path.Combine(_projects.GetById(id)!.Paths.Output, ".git"), Path.Combine(_outer, ".git", "moved"));

        (await _service.WarnAboutSharedRepositoriesAsync()).Should().BeEmpty("it works in the person's repository on purpose");
        Directory.Exists(Path.Combine(source, ".git")).Should().BeFalse();
    }

    private static void CommitAll(string folder, string message)
    {
        Git(folder, "add", "-A");
        Git(folder, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", message);
    }

    private static string Git(string folder, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, $"git {string.Join(' ', args)}: {error.Result}");
        return output.Trim();
    }
}
