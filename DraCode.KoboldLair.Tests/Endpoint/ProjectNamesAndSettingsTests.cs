using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Birko.Security;
using Birko.Communication.WebSocket.Messaging;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Server.Services.CommandHandlers;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DraCode.KoboldLair.Tests.Endpoint;

/// <summary>
/// TASK-363: a project's name gives it a folder of its own, its file browser stays in that folder, and its whole
/// configuration is held to the rules the single settings have.
/// </summary>
public class ProjectNamesAndSettingsTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "kl-names", Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly WebApplicationFactory<Program> _host;

    public ProjectNamesAndSettingsTests()
    {
        _root = Path.Combine(_temp, "projects");
        Directory.CreateDirectory(_root);
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["KoboldLair:ProjectsPath"] = _root,
                    // The REST routes exist only with sign-in on
                    ["Authentication:Jwt:Enabled"] = "true",
                    ["Authentication:Jwt:Secret"] = "test-secret-key-at-least-32-characters-long-xyz",
                    ["Authentication:Jwt:Issuer"] = "KoboldLair",
                    ["Authentication:Jwt:Audience"] = "KoboldLair",
                }));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
    }

    public void Dispose()
    {
        try { _host.Dispose(); } catch (AggregateException) { }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_temp, recursive: true); } catch { }
    }

    private ProjectService Projects => _host.Services.GetRequiredService<ProjectService>();

    private HttpClient SignedIn()
    {
        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", _host.Services.GetRequiredService<ITokenProvider>().GenerateToken(
            new Dictionary<string, string> { ["sub"] = "github:1", ["scope"] = "view_own,manage_projects" }).Token);
        return client;
    }

    public static TheoryData<string> NamesWithoutAFolder => new() { ".", "..", " .. ", "/", "///", "../..", ".home", "shop." };

    [Theory]
    [MemberData(nameof(NamesWithoutAFolder))]
    public async Task A_name_that_gives_no_folder_of_its_own_is_refused_everywhere(string name)
    {
        var client = SignedIn();

        var reply = await client.PostAsJsonAsync("/api/v1/projects", new { name, specificationContent = "# x" });
        var dragon = () => _host.Services.GetRequiredService<DragonService>()
            .ResolveProjectFolder(new DragonSession { SessionId = "s", OwnerSub = "github:1" }, name);
        var service = () => Projects.CreateProjectFolder(name);

        reply.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        dragon.Should().Throw<InvalidOperationException>().WithMessage("*cannot be a project's name*");
        service.Should().Throw<ArgumentException>();
        Projects.GetAllProjects().Should().BeEmpty();
        File.Exists(Path.Combine(_root, "specification.md")).Should().BeFalse();
        File.Exists(Path.Combine(_temp, "specification.md")).Should().BeFalse();
    }

    [Fact]
    public void A_backslash_never_reaches_a_folder_name()
    {
        // Windows replaces it; elsewhere it would stay in the name, and paths here read it as a separator
        if (OperatingSystem.IsWindows())
            Path.GetFileName(Projects.CreateProjectFolder("a\\b")).Should().Be("a_b");
        else
            FluentActions.Invoking(() => Projects.CreateProjectFolder("a\\b")).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("My Shop")]
    [InlineData("shop v1.2")]
    [InlineData("obchod č. 5")]
    public async Task An_ordinary_name_is_accepted(string name)
    {
        var reply = await SignedIn().PostAsJsonAsync("/api/v1/projects", new { name, specificationContent = "# x" });

        reply.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task The_file_browser_stays_in_the_project()
    {
        var project = await NewProjectAsync();
        var folder = project.Paths.Output;
        Directory.CreateDirectory(Path.Combine(folder, "src"));
        File.WriteAllText(Path.Combine(folder, "src", "inside.cs"), "x");
        var outside = Path.Combine(_temp, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "hidden.txt"), "x");
        var linked = TryLink(Path.Combine(folder, "link"), outside);
        var tool = new ViewWorkspaceTool(new CallerProjects(Projects.GetAllProjects, () => true), _root);
        Task<string> Browse(string? path) => tool.ExecuteAsync("", path == null
            ? new() { ["action"] = "tree", ["project"] = project.Id }
            : new() { ["action"] = "tree", ["project"] = project.Id, ["path"] = path });

        (await Browse("src")).Should().Contain("inside.cs");
        var there = await Browse(outside);
        var notThere = await Browse(outside + "-no");
        there.Should().NotContain("hidden.txt");
        there.Replace(outside, "").Should().Be(notThere.Replace(outside + "-no", ""), "it does not tell which folders exist");
        (await Browse(Path.Combine("..", "..", "outside"))).Should().NotContain("hidden.txt");
        if (linked)
        {
            (await Browse("link")).Should().NotContain("hidden.txt");
            (await Browse(null)).Should().Contain("link").And.NotContain("hidden.txt");
        }
    }

    public static TheoryData<string> RefusedSettings => new()
    {
        """{"security":{"allowedExternalPaths":["ROOT"],"sandboxMode":"relaxed"}}""",
        """{"security":{"allowedExternalPaths":["src/lib"],"sandboxMode":"relaxed"}}""",
        """{"security":{"allowedExternalPaths":[""],"sandboxMode":"relaxed"}}""",
        """{"security":{"allowedExternalPaths":[],"sandboxMode":"open"}}""",
        """{"agents":{"kobold":{"maxParallel":100000}}}""",
        """{"agents":{"kobold":{"timeout":-1}}}""",
        """{"agents":{"kobold":null}}""",
        """{"agents":{"kobold":{"maxParallel":7}},"security":{"sandboxMode":"open"}}""",
    };

    [Theory]
    [MemberData(nameof(RefusedSettings))]
    public async Task A_whole_configuration_that_breaks_a_rule_is_refused_and_changes_nothing(string settings)
    {
        var project = await NewProjectAsync();
        var before = JsonSerializer.Serialize(new { project.Agents, project.Security });

        var act = () => UpdateAsync(project.Id, settings.Replace("ROOT", JsonEncodedText.Encode(Path.GetPathRoot(_root)!).ToString()));

        await act.Should().ThrowAsync<WebSocketCommandException>();
        var stored = Projects.GetProject(project.Id)!;
        JsonSerializer.Serialize(new { stored.Agents, stored.Security }).Should().Be(before);
    }

    [Fact]
    public async Task A_valid_whole_configuration_is_stored_with_its_paths_resolved()
    {
        var project = await NewProjectAsync();
        var path = Path.Combine(_temp, "lib") + Path.DirectorySeparatorChar;

        await UpdateAsync(project.Id, JsonSerializer.Serialize(new
        {
            agents = new { kobold = new { maxParallel = 7 } },
            security = new { allowedExternalPaths = new[] { path }, sandboxMode = "Relaxed" },
        }));

        var stored = Projects.GetProject(project.Id)!;
        stored.Agents.Kobold.MaxParallel.Should().Be(7);
        stored.Security.SandboxMode.Should().Be("relaxed");
        stored.Security.AllowedExternalPaths.Should().Equal(Path.TrimEndingDirectorySeparator(path));
    }

    private Task<object> UpdateAsync(string projectId, string settings)
    {
        var data = System.Text.Json.Nodes.JsonNode.Parse(settings)!.AsObject();
        data["projectId"] = projectId;
        var handler = new ProjectConfigCommandHandler(Projects, _host.Services.GetRequiredService<ProviderConfigurationService>(),
            _host.Services.GetRequiredService<IProjectRepository>());
        return handler.UpdateProjectConfigFullAsync(JsonSerializer.SerializeToElement(data));
    }

    private async Task<Project> NewProjectAsync()
    {
        var folder = await Projects.CreateProjectFolderAsync("shop");
        File.WriteAllText(Path.Combine(folder, "specification.md"), "# shop");
        return Projects.RegisterProject("shop", Path.Combine(folder, "specification.md"), "github:1");
    }

    /// <summary>A symlink, or on Windows without the right to make one a junction.</summary>
    private static bool TryLink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!OperatingSystem.IsWindows())
            return false;
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        mklink.WaitForExit();
        return mklink.ExitCode == 0;
    }
}
