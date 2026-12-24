using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Public previews' publishing side (TASK-143, FEATURE-026 D23): a chosen workspace folder holding index.html is copied,
/// regular files only and no dot-files, within the caps, to <c>Previews:Path/&lt;name&gt;/</c>; the name is stable until
/// Unpublish; 30 days after a publish the owner is reminded; nothing works until the path and the domain are set.
/// </summary>
public class PreviewServiceTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _previews = null!;
    private SqlProjectRepository _repo = null!;
    private readonly ManualClock _clock = new();

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"kl-preview-{Guid.NewGuid():N}");
        _previews = Path.Combine(_dir, "previews");
        Directory.CreateDirectory(_dir);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private PreviewService Service(string? path = "use", string? domain = "preview.example", long maxBytes = 100 * 1024 * 1024, int maxFiles = 5000) =>
        new(_repo, new PreviewOptions
        {
            Path = path == "use" ? _previews : path,
            Domain = domain,
            MaxBytes = maxBytes,
            MaxFiles = maxFiles,
        }, _clock);

    /// <summary>A project whose workspace holds <paramref name="files"/> (relative path → content).</summary>
    private async Task<Project> ProjectWith(string name, params (string Path, string Content)[] files)
    {
        var folder = Path.Combine(_dir, name);
        var project = new Project { Id = Guid.NewGuid().ToString(), Name = name, OwnerId = "owner" };
        project.Paths.Output = folder;
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(Workspace(project), path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        await _repo.AddAsync(project);
        return project;
    }

    private static string Workspace(Project project) => ProjectWorkspace.For(project);

    private string Published(Project project) => Path.Combine(_previews, _repo.GetById(project.Id)!.Preview!.Name);

    [Fact]
    public async Task Nothing_publishes_until_the_path_and_the_domain_are_set()
    {
        var project = await ProjectWith("game", ("index.html", "<h1>hi</h1>"));

        Service(path: null).IsConfigured.Should().BeFalse();
        Service(domain: null).IsConfigured.Should().BeFalse();
        Service().IsConfigured.Should().BeTrue();

        var result = await Service(domain: null).PublishAsync(project.Id, null);
        result.Outcome.Should().Be(PreviewOutcome.NotConfigured);
        _repo.GetById(project.Id)!.Preview.Should().BeNull();
    }

    [Fact]
    public async Task The_suggested_folder_is_the_build_output_holding_index_html_else_the_workspace()
    {
        var built = await ProjectWith("built", ("index.html", "src"), ("dist/index.html", "built"), ("public/index.html", "static"));
        var plain = await ProjectWith("plain", ("index.html", "x"), ("app.js", "y"));
        var none = await ProjectWith("none", ("readme.md", "x"));

        Service().SuggestFolder(built).Should().Be("dist");
        Service().SuggestFolder(plain).Should().Be("");
        Service().SuggestFolder(none).Should().BeNull();
    }

    [Fact]
    public async Task Publish_copies_regular_files_skips_dot_entries_and_records_the_preview()
    {
        var project = await ProjectWith("Flappy Dragon",
            ("dist/index.html", "<h1>game</h1>"), ("dist/js/app.js", "play()"), ("dist/.env", "SECRET=1"),
            ("dist/.git/config", "[core]"), ("dist/assets/.hidden.png", "x"));
        var linked = TryLink(Path.Combine(Workspace(project), "dist", "secrets"), Path.Combine(_dir, "outside"));

        var result = await Service().PublishAsync(project.Id, "dist");

        result.Outcome.Should().Be(PreviewOutcome.Published, result.Message);
        var preview = _repo.GetById(project.Id)!.Preview!;
        preview.Name.Should().MatchRegex("^flappy-dragon-[a-z0-9]{6}$");
        preview.SourceFolder.Should().Be("dist");
        preview.Files.Should().Be(2);
        preview.Bytes.Should().Be("<h1>game</h1>".Length + "play()".Length);
        preview.PublishedAt.Should().Be(_clock.UtcNow);
        preview.RemindAt.Should().Be(_clock.UtcNow.AddDays(30));
        result.Url.Should().Be($"https://{preview.Name}.preview.example/");

        var target = Published(project);
        Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(target, f).Replace('\\', '/'))
            .Should().BeEquivalentTo("index.html", "js/app.js");
        result.Skipped.Should().Contain(".env").And.Contain(".git").And.Contain("assets/.hidden.png");
        linked.Should().BeTrue("the test needs a link to prove one is never followed");
        result.Skipped.Should().Contain("secrets");
    }

    /// <summary>
    /// A folder reached through a link is refused wherever the link is (TASK-349): in the middle of the path, as its last
    /// folder, or as the workspace itself. Its files are outside the workspace though its path reads as inside.
    /// </summary>
    [Theory]
    [InlineData("out", "out/site", "'out' is a link")]
    [InlineData("deep/er/out", "deep/er/out/site", "'deep/er/out' is a link")]
    [InlineData("deep/er/out", "deep\\er\\..\\er\\out\\site", "'deep/er/out' is a link")]
    [InlineData("out", "out", "'out' is a link")]
    [InlineData("", "site", "'workspace' is a link")]
    [InlineData("", "", "'workspace' is a link")]
    public async Task A_folder_reached_through_a_link_is_refused(string link, string folder, string said)
    {
        var outside = Path.Combine(_dir, "outside");
        Directory.CreateDirectory(Path.Combine(outside, "site"));
        File.WriteAllText(Path.Combine(outside, "index.html"), "not the project's");
        File.WriteAllText(Path.Combine(outside, "site", "index.html"), "not the project's");
        var project = await ProjectWith("linked", ("deep/er/readme.md", "x"));
        var at = Path.GetFullPath(Path.Combine(Workspace(project), link));
        if (link == "")
            Directory.Delete(at, recursive: true);
        TryLink(at, outside).Should().BeTrue("the test needs a link to prove one is never followed");

        var result = await Service().PublishAsync(project.Id, folder);

        result.Outcome.Should().Be(PreviewOutcome.Refused);
        result.Message.Should().Contain(said);
        Directory.Exists(_previews).Should().BeFalse("nothing was copied");
    }

    [Fact]
    public async Task An_imported_projects_source_may_itself_be_a_link_its_owner_gave()
    {
        var real = Path.Combine(_dir, "real");
        var source = Path.Combine(_dir, "source");
        TryLink(source, real).Should().BeTrue();
        Directory.CreateDirectory(Path.Combine(real, "dist"));
        File.WriteAllText(Path.Combine(real, "dist", "index.html"), "<h1>mine</h1>");
        var project = await ProjectWith("imported");
        project.Metadata["IsExistingProject"] = "true";
        project.Metadata["SourcePath"] = source;
        await _repo.UpdateAsync(project);

        var result = await Service().PublishAsync(project.Id, "dist");

        result.Outcome.Should().Be(PreviewOutcome.Published, result.Message);
    }

    [Theory]
    [InlineData("missing-index")]
    [InlineData("../elsewhere")]
    [InlineData("too-many")]
    [InlineData("too-big")]
    public async Task Publish_refuses_and_publishes_nothing(string folder)
    {
        var project = await ProjectWith("refused", ("missing-index/app.js", "x"), ("too-many/index.html", "a"), ("too-many/b.js", "b"),
            ("too-many/c.js", "c"), ("too-big/index.html", new string('x', 64)));
        Directory.CreateDirectory(Path.Combine(_dir, "refused", "elsewhere"));
        File.WriteAllText(Path.Combine(_dir, "refused", "elsewhere", "index.html"), "outside the workspace");

        var result = await Service(maxBytes: 32, maxFiles: 2).PublishAsync(project.Id, folder);

        result.Outcome.Should().Be(PreviewOutcome.Refused);
        result.Message.Should().NotBeNullOrWhiteSpace();
        _repo.GetById(project.Id)!.Preview.Should().BeNull();
        (Directory.Exists(_previews) ? Directory.EnumerateFileSystemEntries(_previews) : []).Should().BeEmpty();
    }

    [Fact]
    public async Task Republishing_keeps_the_address_and_replaces_the_files()
    {
        var project = await ProjectWith("game", ("index.html", "v1"), ("old.js", "gone soon"));
        var service = Service();
        var first = await service.PublishAsync(project.Id, null);
        File.Delete(Path.Combine(Workspace(project), "old.js"));
        File.WriteAllText(Path.Combine(Workspace(project), "index.html"), "v2");
        _clock.Advance(TimeSpan.FromDays(10));

        var second = await service.PublishAsync(project.Id, null);

        second.Url.Should().Be(first.Url);
        File.ReadAllText(Path.Combine(Published(project), "index.html")).Should().Be("v2");
        File.Exists(Path.Combine(Published(project), "old.js")).Should().BeFalse();
        _repo.GetById(project.Id)!.Preview!.RemindAt.Should().Be(_clock.UtcNow.AddDays(30), "a republish restarts the reminder clock");
        Directory.EnumerateDirectories(_previews).Should().ContainSingle("no staging copy is left behind");
    }

    [Fact]
    public async Task Unpublish_removes_the_files_and_the_next_publish_gets_a_new_address()
    {
        var project = await ProjectWith("game", ("index.html", "v1"));
        var service = Service();
        var first = await service.PublishAsync(project.Id, null);
        var target = Published(project);

        (await service.UnpublishAsync(project.Id)).Should().BeTrue();

        Directory.Exists(target).Should().BeFalse();
        _repo.GetById(project.Id)!.Preview.Should().BeNull();
        (await service.PublishAsync(project.Id, null)).Url.Should().NotBe(first.Url);
        (await service.UnpublishAsync(Guid.NewGuid().ToString())).Should().BeFalse();
    }

    [Fact]
    public async Task A_preview_is_due_for_its_reminder_after_30_days_once_until_kept()
    {
        var project = await ProjectWith("game", ("index.html", "v1"));
        var service = Service();
        await service.PublishAsync(project.Id, null);

        _clock.Advance(TimeSpan.FromDays(30) - TimeSpan.FromMinutes(1));
        service.TakeDueReminders().Should().BeEmpty();

        _clock.Advance(TimeSpan.FromMinutes(1));
        var due = service.TakeDueReminders();
        due.Should().ContainSingle(p => p.Id == project.Id);
        service.TakeDueReminders().Should().BeEmpty("one reminder, until the owner keeps it or publishes again");
        _repo.GetById(project.Id)!.Preview.Should().NotBeNull("ignoring a reminder changes nothing");

        (await service.KeepAsync(project.Id)).Should().BeTrue();
        _repo.GetById(project.Id)!.Preview!.RemindAt.Should().Be(_clock.UtcNow.AddDays(30));
        _clock.Advance(TimeSpan.FromDays(30));
        service.TakeDueReminders().Should().ContainSingle();
    }

    /// <summary>
    /// A link to a folder outside the workspace: a symlink, or on Windows without developer mode a junction (also a
    /// reparse point, and needing no rights).
    /// </summary>
    private static bool TryLink(string link, string target)
    {
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "id_rsa"), "PRIVATE");
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!OperatingSystem.IsWindows())
            return false;
        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        mklink.WaitForExit();
        return mklink.ExitCode == 0 && Directory.Exists(link);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTime UtcNow { get; private set; } = new(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public void Advance(TimeSpan by) => UtcNow += by;
    }
}
