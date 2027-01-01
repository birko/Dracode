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

    private WebApplicationFactory<Program> CreateFactory(params (string Key, string Value)[] settings) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
        }.Concat(settings.Select(s => new KeyValuePair<string, string?>($"KoboldLair:Verification:{s.Key}", s.Value)))));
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

    // --- TASK-397 ---

    [Fact]
    public async Task A_project_that_gave_up_is_verified_again_when_asked_and_completes_once_the_cause_is_fixed()
    {
        using var factory = CreateFactory();
        var project = await ProjectVerifying(factory, "test -f fixed || exit 127");
        var projects = factory.Services.GetRequiredService<ProjectService>();
        await Service(factory).RunVerificationAsync(project, CancellationToken.None);
        projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.Failed);

        await File.WriteAllTextAsync(Path.Combine(project.Paths.Output, "workspace", "fixed"), "");
        projects.RetryVerification(project.Id).Should().BeTrue();

        var retried = projects.GetProject(project.Id)!;
        retried.Status.Should().Be(ProjectStatus.AwaitingVerification);
        retried.VerificationStatus.Should().Be(VerificationStatus.NotStarted);
        retried.Tracking.ErrorMessage.Should().BeNullOrEmpty();
        retried.VerificationReport.Should().BeNullOrEmpty();
        await Service(factory).RunVerificationAsync(retried, CancellationToken.None);
        projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.Completed);
    }

    [Fact]
    public async Task A_project_failed_for_another_reason_is_not_sent_to_verification()
    {
        using var factory = CreateFactory();
        var project = await ProjectVerifying(factory, "exit 3");
        var projects = factory.Services.GetRequiredService<ProjectService>();
        await Service(factory).RunVerificationAsync(project, CancellationToken.None);
        projects.UpdateProjectStatus(project.Id, ProjectStatus.Failed, "Analysis failed: no areas");

        projects.RetryVerification(project.Id).Should().BeFalse("its last verification failed, but that is not why it stands");

        projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.Failed);
        projects.RetryVerification("no-such-project").Should().BeFalse();
    }

    [Fact]
    public async Task A_cancelled_fix_ends_the_rounds_instead_of_leaving_the_project_in_progress()
    {
        using var factory = CreateFactory();
        var project = await ProjectVerifying(factory, "echo broken; exit 3");
        var projects = factory.Services.GetRequiredService<ProjectService>();
        await Service(factory).RunVerificationAsync(project, CancellationToken.None);
        var file = Path.Combine(project.Paths.Output, "tasks", VerificationFixTasks.FileName);
        var tracker = new TaskTracker();
        await tracker.LoadFromFileAsync(file);
        tracker.UpdateTask(tracker.GetAllTasks().Single(), TaskStatus.Cancelled);
        await tracker.SaveToFileAsync(file);
        projects.UpdateProjectStatus(project.Id, ProjectStatus.AwaitingVerification);

        await Service(factory).RunVerificationAsync(projects.GetProject(project.Id)!, CancellationToken.None);

        projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.Failed);
        projects.GetProject(project.Id)!.VerificationReport.Should().Contain("its fix task was cancelled");
        (await FixTaskCount(project)).Should().Be(1);
    }

    [Theory]
    [InlineData("Enabled", "false", false, true)]
    [InlineData("Enabled", "false", true, true)]
    [InlineData("SkipForImportedProjects", "true", true, true)]
    [InlineData("SkipForImportedProjects", "true", false, false)]
    [InlineData("Enabled", "true", true, false)] // as shipped: an imported project is verified
    public async Task The_settings_that_switch_verification_off_are_followed(string setting, string value, bool imported, bool skipped)
    {
        using var factory = CreateFactory((setting, value));
        var project = await ProjectVerifying(factory, "echo x > ran");
        var projects = factory.Services.GetRequiredService<ProjectService>();
        var code = Path.Combine(project.Paths.Output, "workspace");
        if (imported)
        {
            project.Metadata["IsExistingProject"] = "true";
            project.Metadata["SourcePath"] = code;
            projects.UpdateProject(project);
        }

        await Service(factory).RunVerificationAsync(projects.GetProject(project.Id)!, CancellationToken.None);

        var after = projects.GetProject(project.Id)!;
        after.Status.Should().Be(ProjectStatus.Completed);
        after.VerificationStatus.Should().Be(skipped ? VerificationStatus.Skipped : VerificationStatus.Passed);
        File.Exists(Path.Combine(code, "ran")).Should().Be(!skipped);
        if (skipped)
            after.VerificationReport.Should().Contain($"KoboldLair:Verification:{setting}");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task Without_steps_from_Wyrm_the_projects_build_files_give_them(string steps)
    {
        using var factory = CreateFactory();
        var project = await ProjectVerifying(factory, "unused");
        await File.WriteAllTextAsync(Path.Combine(project.Paths.Output, "wyrm-recommendation.json"), "{ \"VerificationSteps\": " + steps + " }");
        await File.WriteAllTextAsync(Path.Combine(project.Paths.Output, "workspace", "package.json"), "{ not json");

        await Service(factory).RunVerificationAsync(project, CancellationToken.None);

        var after = factory.Services.GetRequiredService<ProjectService>().GetProject(project.Id)!;
        after.VerificationChecks.Select(c => c.Command).Should().Equal("npm run build --if-present", "npm run test --if-present");
        after.Status.Should().NotBe(ProjectStatus.Completed, "the broken build is found");
    }

    [Fact]
    public async Task An_error_in_the_verification_itself_gives_up_after_three_in_a_row_and_tells_the_person()
    {
        using var factory = CreateFactory();
        var project = await ProjectVerifying(factory, "true");
        var recommendation = Path.Combine(project.Paths.Output, "wyrm-recommendation.json");
        var good = await File.ReadAllTextAsync(recommendation);
        var projects = factory.Services.GetRequiredService<ProjectService>();
        var service = Service(factory);
        async Task Cycle(string content)
        {
            await File.WriteAllTextAsync(recommendation, content);
            await service.RunVerificationAsync(projects.GetProject(project.Id)!, CancellationToken.None);
        }

        await Cycle("{ broken");
        await Cycle("{ broken");
        projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.AwaitingVerification, "it may pass next time");
        await Cycle(good); // not in a row any more
        projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.Completed);
        projects.UpdateProjectStatus(project.Id, ProjectStatus.AwaitingVerification);
        await Cycle("{ broken");
        await Cycle("{ broken");
        projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.AwaitingVerification);
        await Cycle("{ broken");

        var after = projects.GetProject(project.Id)!;
        after.Status.Should().Be(ProjectStatus.Failed);
        after.VerificationReport.Should().Contain("3 times in a row");
        factory.Services.GetRequiredService<ProjectNotificationService>().GetPendingNotifications(project.Name)
            .Should().ContainSingle(n => n.Type == ProjectNotificationService.VerificationFailedType);
        projects.RetryVerification(project.Id).Should().BeTrue();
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
