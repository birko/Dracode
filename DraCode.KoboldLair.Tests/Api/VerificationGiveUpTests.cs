using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Birko.Security;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Api;

/// <summary>
/// The verification service stops a project whose verification cannot pass (TASK-263): after <c>MaxFixRounds</c> fix
/// rounds for a check, or at once for a check whose command cannot run here, the project goes to Failed with the report
/// saying why, and the person sees it in the bell and in Needs you; no further fix task is filed.
/// </summary>
public class VerificationGiveUpTests : IDisposable
{
    private const string Secret = "test-secret-key-at-least-32-characters-long-xyz";
    private const string Owner = "11111111-1111-1111-1111-111111111111";
    private readonly string _projectsPath = Path.Combine(Path.GetTempPath(), "kl-giveup-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_projectsPath)) Directory.Delete(_projectsPath, recursive: true); } catch { }
    }

    private WebApplicationFactory<Program> CreateFactory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:Jwt:Secret"] = Secret,
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["KoboldLair:ProjectsPath"] = _projectsPath,
            ["KoboldLair:Verification:MaxFixRounds"] = "2",
        }));
        builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
    });

    private static string Token(WebApplicationFactory<Program> factory) =>
        factory.Services.GetRequiredService<ITokenProvider>().GenerateToken(new Dictionary<string, string>
        {
            ["sub"] = Owner, ["scope"] = "view_own,manage_projects,execute_agents"
        }).Token;

    /// <summary>A project waiting on verification whose one step runs <paramref name="command"/>.</summary>
    private static async Task<Project> ProjectVerifying(WebApplicationFactory<Program> factory, string command, string priority = "Critical")
    {
        var client = factory.CreateClient();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/projects")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", Token(factory)) },
            Content = new StringContent(JsonSerializer.Serialize(new { name = "Verify", lifecycleEnabled = false }), Encoding.UTF8, "application/json")
        };
        var resp = await client.SendAsync(req);
        var id = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        var projects = factory.Services.GetRequiredService<ProjectService>();
        var project = projects.GetProject(id)!;
        Directory.CreateDirectory(Path.Combine(project.Paths.Output, "workspace"));
        await File.WriteAllTextAsync(Path.Combine(project.Paths.Output, "wyrm-recommendation.json"), JsonSerializer.Serialize(new
        {
            VerificationSteps = new[] { new { CheckType = "test", Command = command, Priority = priority, TimeoutSeconds = 60 } }
        }));
        projects.UpdateProjectStatus(id, ProjectStatus.AwaitingVerification);
        return projects.GetProject(id)!;
    }

    private static WyvernVerificationService Service(WebApplicationFactory<Program> factory) => new(
        NullLogger<WyvernVerificationService>.Instance,
        factory.Services.GetRequiredService<ProjectService>(),
        factory.Services.GetRequiredService<IConfiguration>(),
        notifications: factory.Services.GetRequiredService<ProjectNotificationService>());

    private static async Task FinishFixes(Project project)
    {
        var file = Path.Combine(project.Paths.Output, "tasks", VerificationFixTasks.FileName);
        var tracker = new TaskTracker();
        await tracker.LoadFromFileAsync(file);
        foreach (var t in tracker.GetAllTasks())
            tracker.UpdateTask(t, TaskStatus.Done);
        await tracker.SaveToFileAsync(file);
    }

    private static async Task<int> FixTaskCount(Project project)
    {
        var file = Path.Combine(project.Paths.Output, "tasks", VerificationFixTasks.FileName);
        var tracker = new TaskTracker();
        if (File.Exists(file))
            await tracker.LoadFromFileAsync(file);
        return tracker.GetAllTasks().Count;
    }

    [Fact]
    public async Task After_MaxFixRounds_the_project_fails_and_the_person_is_told_without_another_fix_task()
    {
        using var factory = CreateFactory();
        var project = await ProjectVerifying(factory, "echo \"round $RANDOM failed\"; exit 3");
        var service = Service(factory);
        var projects = factory.Services.GetRequiredService<ProjectService>();

        for (var round = 1; round <= 2; round++)
        {
            await service.RunVerificationAsync(projects.GetProject(project.Id)!, CancellationToken.None);
            projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.InProgress, $"fix round {round} was filed");
            await FinishFixes(project);
            projects.UpdateProjectStatus(project.Id, ProjectStatus.AwaitingVerification);
        }

        await service.RunVerificationAsync(projects.GetProject(project.Id)!, CancellationToken.None);

        var after = projects.GetProject(project.Id)!;
        after.Status.Should().Be(ProjectStatus.Failed);
        after.VerificationStatus.Should().Be(VerificationStatus.Failed);
        after.VerificationReport.Should().Contain("Gave up").And.Contain("2 fix rounds");
        (await FixTaskCount(project)).Should().Be(2, "no third fix task");
        factory.Services.GetRequiredService<ProjectNotificationService>().GetPendingNotifications(project.Name)
            .Should().Contain(n => n.Type == ProjectNotificationService.VerificationFailedType && n.Message.Contains("test"));
    }

    [Theory]
    [InlineData("Critical")]
    [InlineData("High")]
    public async Task A_verification_cut_off_by_the_servers_stop_leaves_nothing_and_runs_again(string priority)
    {
        // TASK-358: a Critical step cut off filed a fix task, and a High one let the project complete unverified
        using var factory = CreateFactory();
        var project = await ProjectVerifying(factory, "echo x >> runs; test -f go || sleep 50", priority);
        var projects = factory.Services.GetRequiredService<ProjectService>();
        var workspace = Path.Combine(project.Paths.Output, "workspace");
        using var stop = new CancellationTokenSource();

        var run = Service(factory).RunVerificationAsync(project, stop.Token);
        for (var i = 0; i < 200 && !File.Exists(Path.Combine(workspace, "runs")); i++)
            await Task.Delay(100);
        File.Exists(Path.Combine(workspace, "runs")).Should().BeTrue("the step is running");
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        var after = projects.GetProject(project.Id)!;
        after.Status.Should().Be(ProjectStatus.AwaitingVerification);
        after.VerificationStatus.Should().Be(VerificationStatus.NotStarted);
        after.VerificationStartedAt.Should().BeNull();
        after.VerificationCompletedAt.Should().BeNull();
        after.VerificationReport.Should().BeNullOrEmpty();
        after.VerificationChecks.Should().BeEmpty();
        (await FixTaskCount(project)).Should().Be(0);

        await File.WriteAllTextAsync(Path.Combine(workspace, "go"), "");
        await Service(factory).RunVerificationAsync(after, CancellationToken.None);

        projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.Completed);
        projects.GetProject(project.Id)!.VerificationChecks.Should().ContainSingle(c => c.Passed);
        (await File.ReadAllLinesAsync(Path.Combine(workspace, "runs"))).Should().HaveCount(2, "the step ran once more");
    }

    [Fact]
    public async Task A_check_whose_command_cannot_run_here_fails_the_project_at_once()
    {
        using var factory = CreateFactory();
        var project = await ProjectVerifying(factory, "definitely-not-a-command-kl263 --run");
        var projects = factory.Services.GetRequiredService<ProjectService>();

        await Service(factory).RunVerificationAsync(project, CancellationToken.None);

        var after = projects.GetProject(project.Id)!;
        after.Status.Should().Be(ProjectStatus.Failed);
        after.VerificationReport.Should().Contain("cannot run");
        (await FixTaskCount(project)).Should().Be(0);
    }

    [Fact]
    public async Task A_project_that_gave_up_is_in_Needs_you()
    {
        using var factory = CreateFactory();
        var project = await ProjectVerifying(factory, "definitely-not-a-command-kl263 --run");
        await Service(factory).RunVerificationAsync(project, CancellationToken.None);

        var client = factory.CreateClient();
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/needs-you")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", Token(factory)) }
        };
        var items = JsonDocument.Parse(await (await client.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;

        items.EnumerateArray().Should().Contain(i => i.GetProperty("kind").GetString() == "verification_failed"
                                                     && i.GetProperty("projectId").GetString() == project.Id);
    }
}
