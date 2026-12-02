using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>Warden's <c>preview</c> tool (TASK-143): status, publish, unpublish and keep, for the caller's own projects only.</summary>
public class PreviewToolTests : IAsyncLifetime
{
    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private PreviewService _previews = null!;
    private Project _mine = null!;
    private Project _theirs = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"kl-preview-tool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
        _previews = new PreviewService(_repo, new PreviewOptions { Path = Path.Combine(_dir, "previews"), Domain = "preview.example" });
        _mine = await ProjectAsync("mine");
        _theirs = await ProjectAsync("theirs");
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private async Task<Project> ProjectAsync(string name)
    {
        var project = new Project { Name = name, OwnerId = name };
        project.Paths.Output = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.Combine(project.Paths.Output, "workspace"));
        File.WriteAllText(Path.Combine(project.Paths.Output, "workspace", "index.html"), name);
        await _repo.AddAsync(project);
        return project;
    }

    private PreviewTool Tool(PreviewService? previews = null) => new(
        nameOrId => _repo.GetByName(nameOrId) ?? _repo.GetById(nameOrId),
        () => [(_mine.Id, _mine.Name)],
        previews ?? _previews);

    private Task<string> RunAsync(string action, string project, string? folder = null, PreviewService? previews = null)
    {
        var input = new Dictionary<string, object> { ["action"] = action, ["project"] = project };
        if (folder != null) input["folder"] = folder;
        return Tool(previews).ExecuteAsync(_dir, input);
    }

    [Fact]
    public async Task Publish_status_keep_and_unpublish_a_project_of_the_caller()
    {
        (await RunAsync("status", "mine")).Should().Contain("not published");

        var published = await RunAsync("publish", "mine");
        published.Should().Contain("https://mine-").And.Contain(".preview.example/");
        _repo.GetById(_mine.Id)!.Preview.Should().NotBeNull();

        (await RunAsync("status", "mine")).Should().Contain(_previews.UrlOf(_repo.GetById(_mine.Id)!.Preview)!);
        (await RunAsync("keep", "mine")).Should().Contain("stays");

        (await RunAsync("unpublish", "mine")).Should().Contain("Unpublished");
        _repo.GetById(_mine.Id)!.Preview.Should().BeNull();
    }

    [Fact]
    public async Task Another_users_project_reads_as_not_found()
    {
        (await RunAsync("publish", "theirs")).Should().Contain("not found");
        _repo.GetById(_theirs.Id)!.Preview.Should().BeNull();
    }

    [Fact]
    public async Task A_refusal_and_a_server_without_previews_are_said_plainly()
    {
        (await RunAsync("publish", "mine", folder: "no-such-folder")).Should().Contain("no folder");

        var off = new PreviewService(_repo, new PreviewOptions());
        (await RunAsync("publish", "mine", previews: off)).Should().Contain("not set up");
    }
}
