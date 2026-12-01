using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Projects;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// What may be granted as a project's external path (TASK-122): a fully qualified path, stored resolved, and never a
/// filesystem root. Before, the path was resolved first and then checked for being rooted, which a resolved path always
/// is, so a relative path was granted against the server's working directory; and the tool said "granted" when the add
/// was refused. Agents' file access is checked by Birko's <c>PathHelper.IsPathSafe</c> against what is stored here.
/// </summary>
public class ExternalPathRuleTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_external_paths_{Guid.NewGuid():N}");
    private SqlProjectRepository _repo = null!;
    private Project _project = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
        _project = new Project { Name = "shop", OwnerId = "owner" };
        await _repo.AddAsync(_project);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private IReadOnlyList<string> Stored() => _repo.GetAllowedExternalPaths(_project.Id);

    [Theory]
    [InlineData("secrets")]
    [InlineData("../secrets")]
    [InlineData(".")]
    public async Task A_relative_path_is_refused_and_nothing_is_granted(string path)
    {
        var add = () => _repo.AddAllowedExternalPathAsync(_project.Id, path);

        (await add.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("absolute");
        Stored().Should().BeEmpty();
    }

    [Fact]
    public async Task A_drive_relative_or_root_relative_path_is_refused()
    {
        // Rooted but not fully qualified: "C:shared" (the drive's current folder) and "\shared" (the current drive's root)
        var drive = Path.GetPathRoot(_dir)!.TrimEnd('\\', '/');
        foreach (var path in OperatingSystem.IsWindows() ? new[] { $"{drive}shared", "\\shared" } : Array.Empty<string>())
        {
            var add = () => _repo.AddAllowedExternalPathAsync(_project.Id, path);
            await add.Should().ThrowAsync<ArgumentException>(path);
        }
        Stored().Should().BeEmpty();
    }

    [Fact]
    public async Task A_filesystem_root_is_refused()
    {
        var add = () => _repo.AddAllowedExternalPathAsync(_project.Id, Path.GetPathRoot(_dir)!);

        (await add.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("root");
        Stored().Should().BeEmpty();
    }

    [Fact]
    public async Task An_absolute_path_through_dot_dot_is_stored_resolved()
    {
        await _repo.AddAllowedExternalPathAsync(_project.Id, Path.Combine(_dir, "a", "..", "shared"));

        Stored().Should().Equal(Path.Combine(_dir, "shared"));
    }

    [Fact]
    public async Task A_name_containing_two_dots_is_allowed()
    {
        var path = Path.Combine(_dir, "release..notes");

        await _repo.AddAllowedExternalPathAsync(_project.Id, path);

        Stored().Should().Equal(path);
    }

    [Fact]
    public async Task An_agent_may_reach_a_granted_path_and_nothing_else_outside_its_workspace()
    {
        // What the file tools ask (Birko's PathHelper.IsPathSafe), against the workspace and the stored grants
        var workspace = Path.Combine(_dir, "workspace");
        var shared = Path.Combine(_dir, "shared");
        await _repo.AddAllowedExternalPathAsync(_project.Id, Path.Combine(_dir, "x", "..", "shared"));

        Birko.Helpers.PathHelper.IsPathSafe(Path.Combine(shared, "notes.md"), workspace, Stored()).Should().BeTrue();
        Birko.Helpers.PathHelper.IsPathSafe(Path.Combine(_dir, "private", "keys.txt"), workspace, Stored()).Should().BeFalse();
        Birko.Helpers.PathHelper.IsPathSafe(Path.Combine(workspace, "..", "private", "keys.txt"), workspace, Stored()).Should().BeFalse(
            "a '..' out of the workspace is resolved before the check");
        Birko.Helpers.PathHelper.IsPathSafe(Path.Combine(_dir, "shared-but-not", "x.md"), workspace, Stored()).Should().BeFalse(
            "a sibling whose name starts like a grant is not under it");
    }

    [Fact]
    public async Task The_tool_reports_a_refused_path_instead_of_claiming_it_was_granted()
    {
        // "." exists relative to the test's working directory, so the tool's existence check lets it through to the rule
        var tool = new ExternalPathTool(_repo.GetAllowedExternalPaths, _repo.AddAllowedExternalPathAsync,
            _repo.RemoveAllowedExternalPathAsync, () => new List<(string, string)> { (_project.Id, _project.Name) });

        var reply = await tool.ExecuteAsync(".", new Dictionary<string, object> { ["action"] = "add", ["project"] = "shop", ["path"] = "." });

        reply.Should().StartWith("Error").And.Contain("absolute").And.NotContain("granted");
        Stored().Should().BeEmpty();
    }
}
