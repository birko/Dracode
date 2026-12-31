using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.Security;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Server.Services;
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
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-351: a feature whose tasks were all done stayed "assigned", as Drake asked by its tasks' ids and Wyvern knew them
/// by the analysis's, and its "ready to merge" notification would have been filed under the project's id, where nothing
/// looks. Through the server's own services, its Drakes and a real repository: the feature follows its tasks in every area,
/// in the saved features file, and its branch is offered in the bell and in Needs you until it is merged or reopened.
/// </summary>
public class FeatureCompletionTests : IAsyncLifetime
{
    private const string Owner = "github:4242";
    private const string Branch = "feature/f1-login";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kl-feature-completion", Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<Program> _host = null!;
    private Project _project = null!;
    private string _folder = null!;

    private DrakeFactory Drakes => _host.Services.GetRequiredService<DrakeFactory>();
    private ProjectService Projects => _host.Services.GetRequiredService<ProjectService>();

    public Task InitializeAsync()
    {
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:Jwt:Secret"] = "test-secret-key-at-least-32-characters-long-xyz",
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["KoboldLair:ProjectsPath"] = _root,
            ["KoboldLair:Planning:HandoffNotes"] = "false",
            ["KoboldLair:DefaultProvider"] = "test-ollama",
            ["KoboldLair:Providers:0:Name"] = "test-ollama",
            ["KoboldLair:Providers:0:Type"] = "ollama",
            ["KoboldLair:Providers:0:DefaultModel"] = "none",
            ["KoboldLair:Providers:0:RequiresApiKey"] = "false",
            ["KoboldLair:Providers:0:CompatibleAgents:0"] = "all",
            ["KoboldLair:Providers:0:Configuration:baseUrl"] = "http://127.0.0.1:9",
        };
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });

        _folder = Path.GetFullPath(Projects.CreateProjectFolder("Shop"));
        File.WriteAllText(Path.Combine(_folder, "specification.md"), "# Shop");
        SaveFeatures(FeatureStatus.AssignedToWyvern);
        if (!Directory.Exists(Path.Combine(_folder, ".git"))) Git(_folder, "init", "-q", "-b", "main");
        Git(_folder, "add", "-A");
        Git(_folder, "commit", "-q", "--allow-empty", "-m", "init");
        Git(_folder, "branch", Branch);
        _project = Projects.RegisterProject("Shop", Path.Combine(_folder, "specification.md"), Owner, lifecycleEnabled: false);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Drakes.RemoveAllDrakesForProject(_project.Id);
        try { _host.Dispose(); } catch (AggregateException) { }
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal); // git object files are read-only
            Directory.Delete(_root, recursive: true);
        }
        catch { }
        return Task.CompletedTask;
    }

    private static string Git(string folder, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-c", "user.name=test", "-c", "user.email=test@example.com" }.Concat(args))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    private void SaveFeatures(FeatureStatus status)
    {
        var spec = new Specification { Name = "Shop", FilePath = Path.Combine(_folder, "specification.md"), ProjectFolder = _folder };
        spec.Features.Add(new Feature { Id = "f1", Name = "Login", Status = status, GitBranch = Branch });
        spec.Features.Add(new Feature { Id = "f2", Name = "Cart", Status = FeatureStatus.Draft });
        SpecificationService.PersistFeaturesAsync(spec).GetAwaiter().GetResult();
    }

    /// <summary>The Login feature's status in the saved features file, which REST and the chat read.</summary>
    private async Task<FeatureStatus> Login()
    {
        var spec = new Specification();
        await SpecificationService.LoadFeaturesAsync(spec, _folder);
        spec.Features.Single(f => f.Id == "f2").Status.Should().Be(FeatureStatus.Draft);
        return spec.Features.Single(f => f.Id == "f1").Status;
    }

    /// <summary>An area with one task of the Login feature, and the server's Drake for it.</summary>
    private (Drake Drake, TaskRecord Task) Area(string area)
    {
        var file = Path.Combine(_folder, "tasks", $"{area}-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tracker = new TaskTracker();
        tracker.AddTask($"[{area}-1] Build the {area}").FeatureId = "f1";
        tracker.SaveToFile(file);
        _project.Paths.TaskFiles[area] = file;
        Projects.UpdateProject(_project);
        var drake = Drakes.CreateDrake(file, $"Shop:{area}", specificationPath: _project.Paths.Specification, projectId: _project.Id);
        return (drake, drake.GetAllTasks().Single());
    }

    private sealed class Replying(string text, Func<Task>? first = null) : ILlmProvider
    {
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }
        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            if (first != null) await first();
            return new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = text }] };
        }
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>A run of the task that writes a file in the feature's worktree, ended the way a live run ends.</summary>
    private async Task Finish(Drake drake, TaskRecord task)
    {
        var (_, worktree) = await drake.SetupFeatureBranchWorktreeAsync(task);
        worktree.Should().NotBeNull();
        File.WriteAllText(Path.Combine(worktree!, task.Id + ".js"), "// built");
        var kobold = new Kobold(new CodingAgent(new Replying("Built."), new AgentOptions { WorkingDirectory = worktree!, Verbose = false }), "coding");
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, _project.Id);
        await drake.UpdateTaskWithWalAsync(task, TaskStatus.Working, "coding");
        await drake.SaveTasksToFileAsync();
        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2);
        await new TaskCompletionPipeline(drake).SyncTaskFromKoboldAsync(kobold, worktree);
        task.Status.Should().Be(TaskStatus.Done, task.ErrorMessage);
        await drake.ReleaseWorktreeAsync(task, worktree);
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path)
    {
        var token = _host.Services.GetRequiredService<ITokenProvider>().GenerateToken(new Dictionary<string, string>
        {
            ["sub"] = Owner, ["scope"] = "view_own,manage_projects,execute_agents"
        }).Token;
        var response = await _host.CreateClient().SendAsync(
            new HttpRequestMessage(method, path) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        response.StatusCode.Should().Be(HttpStatusCode.OK, path);
        return response;
    }

    private async Task<List<JsonElement>> Listed(string path)
    {
        using var doc = JsonDocument.Parse(await (await Send(HttpMethod.Get, path)).Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    /// <summary>How many unread "ready to merge" the bell and Needs you show; both must agree.</summary>
    private async Task<int> Offered()
    {
        var bell = (await Listed("/api/v1/notifications"))
            .Count(n => n.GetProperty("type").GetString() == "feature_branch_ready" && !n.GetProperty("read").GetBoolean());
        (await Listed("/api/v1/needs-you")).Count(i => i.GetProperty("kind").GetString() == "merge_ready").Should().Be(bell);
        return bell;
    }

    [Fact]
    public async Task A_feature_completes_with_the_last_of_its_tasks_in_any_area_and_its_branch_is_offered_for_merging()
    {
        var (api, apiTask) = Area("api");
        var (web, webTask) = Area("web");
        await api.SaveTasksToFileAsync();
        (await Login()).Should().Be(FeatureStatus.AssignedToWyvern, "none of its tasks was started");

        await Finish(api, apiTask);
        (await Login()).Should().Be(FeatureStatus.InProgress, "the web area's task is still to do");
        (await Offered()).Should().Be(0);

        await Finish(web, webTask);
        (await Login()).Should().Be(FeatureStatus.Completed);
        (await Offered()).Should().Be(1);
        var bell = (await Listed("/api/v1/notifications")).Single(n => n.GetProperty("type").GetString() == "feature_branch_ready");
        bell.GetProperty("projectName").GetString().Should().Be("Shop");
        bell.GetProperty("metadata").GetProperty("branchName").GetString().Should().Be(Branch);
        Directory.Exists(Path.Combine(_root, _project.Id)).Should().BeFalse("nothing is filed under the project's id");

        await web.SaveTasksToFileAsync();
        (await Offered()).Should().Be(1, "it is offered once");
    }

    [Fact]
    public async Task A_save_made_before_the_tasks_commit_does_not_complete_the_feature()
    {
        var (api, task) = Area("api");
        FeatureStatus? meanwhile = null;
        // The handoff note is written between Done and the commit; another task's save can fall there
        api.HandoffNotes = new HandoffNoteWriter(_ => new Replying("## Interface\n- none", async () =>
        {
            task.Status.Should().Be(TaskStatus.Done);
            await api.SaveTasksToFileAsync();
            meanwhile = await Login();
        }));

        await Finish(api, task);

        meanwhile.Should().Be(FeatureStatus.InProgress, "the work is not in the branch yet");
        (await Login()).Should().Be(FeatureStatus.Completed);
        Git(_folder, "log", "--oneline", "main.." + Branch).Should().NotBeEmpty();
        (await Offered()).Should().Be(1);
    }

    [Fact]
    public async Task A_reopened_task_takes_the_offer_back_until_it_is_done_again()
    {
        var (api, task) = Area("api");
        await Finish(api, task);
        (await Offered()).Should().Be(1);

        await api.UpdateTaskWithWalAsync(task, TaskStatus.Unassigned);
        await api.SaveTasksToFileAsync();
        (await Login()).Should().Be(FeatureStatus.InProgress);
        (await Offered()).Should().Be(0);

        await api.UpdateTaskWithWalAsync(task, TaskStatus.Done);
        await api.SaveTasksToFileAsync();
        (await Login()).Should().Be(FeatureStatus.Completed);
        (await Offered()).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_merged_branch_is_no_longer_offered(bool fromTheChat)
    {
        var (api, task) = Area("api");
        await Finish(api, task);
        (await Offered()).Should().Be(1);

        if (fromTheChat)
        {
            var session = new DragonSession { SessionId = Guid.NewGuid().ToString(), OwnerSub = Owner, Permissions = ["view_own", "manage_projects"] };
            _host.Services.GetRequiredService<DragonService>().CreateSessionAgents(session);
            await session.Sentinel!.Tools.Single(t => t.Name == "git_merge").ExecuteAsync(_folder,
                new Dictionary<string, object> { ["project_name"] = "Shop", ["branch_name"] = Branch });
        }
        else
            await Send(HttpMethod.Post, $"/api/v1/projects/{_project.Id}/git/branches/{Uri.EscapeDataString(Branch)}/merge");

        Git(_folder, "log", "--oneline", "-3", "main").Should().Contain("Merge");
        (await Offered()).Should().Be(0);
    }

    [Fact]
    public async Task A_fix_task_works_in_its_features_branch_which_is_offered_once_it_is_done()
    {
        // TASK-371: it carried no feature, so it worked on main, where the unmerged feature's files are not
        var (api, task) = Area("api");
        var fix = (await api.FileFixTaskAsync(task, "acceptance", "an export is missing"))!;

        await Finish(api, task);
        (await Login()).Should().Be(FeatureStatus.InProgress, "the fix still has to go into the branch");
        (await Offered()).Should().Be(0);

        await Finish(api, fix);
        Git(_folder, "ls-tree", "-r", "--name-only", Branch).Should().Contain(fix.Id + ".js").And.Contain(task.Id + ".js");
        Git(_folder, "ls-tree", "-r", "--name-only", "main").Should().NotContain(fix.Id + ".js");
        (await Login()).Should().Be(FeatureStatus.Completed);
        (await Offered()).Should().Be(1);
    }

    [Theory]
    [InlineData(TaskStatus.Done, TaskStatus.Failed, FeatureStatus.Completed)]
    [InlineData(TaskStatus.Done, TaskStatus.Unassigned, FeatureStatus.InProgress)]
    [InlineData(TaskStatus.Failed, TaskStatus.Failed, FeatureStatus.InProgress)]
    public void A_fix_that_was_given_up_does_not_hold_a_feature_whose_tasks_are_done(TaskStatus task, TaskStatus fix, FeatureStatus expected) =>
        FeatureProgress.Changes([new Feature { Id = "f1", Status = FeatureStatus.AssignedToWyvern }],
            [new TaskRecord { Id = "t1", FeatureId = "f1", Status = task }, new TaskRecord { FeatureId = "f1", FixesTaskId = "t1", Status = fix }])
            .Single().Status.Should().Be(expected);

    [Fact]
    public async Task A_branch_that_is_gone_is_not_offered()
    {
        var (api, task) = Area("api");
        Git(_folder, "branch", "-D", Branch);

        await api.UpdateTaskWithWalAsync(task, TaskStatus.Done);
        await api.SaveTasksToFileAsync();

        (await Login()).Should().Be(FeatureStatus.Completed);
        (await Offered()).Should().Be(0);
    }

    [Fact]
    public async Task An_area_that_cannot_be_read_leaves_the_feature_as_it_is()
    {
        var (api, task) = Area("api");
        var web = Path.Combine(_folder, "tasks", "web-tasks.md");
        _project.Paths.TaskFiles["web"] = web;
        Projects.UpdateProject(_project);
        await api.UpdateTaskWithWalAsync(task, TaskStatus.Done);

        await api.SaveTasksToFileAsync();
        (await Login()).Should().Be(FeatureStatus.AssignedToWyvern, "the web area's file is missing");

        File.WriteAllText(Path.ChangeExtension(web, ".json"), "{ broken");
        await api.SaveTasksToFileAsync();
        (await Login()).Should().Be(FeatureStatus.AssignedToWyvern, "the web area's file does not parse");
    }

    [Theory]
    [InlineData(FeatureStatus.AssignedToWyvern, FeatureStatus.Completed, TaskStatus.Done, TaskStatus.Cancelled)]
    [InlineData(FeatureStatus.AssignedToWyvern, FeatureStatus.InProgress, TaskStatus.Working, TaskStatus.Unassigned)]
    [InlineData(FeatureStatus.InProgress, null, TaskStatus.Done, TaskStatus.AwaitingHumanDecision)]
    [InlineData(FeatureStatus.InProgress, null, TaskStatus.Done, TaskStatus.Verify)]
    [InlineData(FeatureStatus.InProgress, null, TaskStatus.Unassigned, TaskStatus.Unassigned)]
    [InlineData(FeatureStatus.InProgress, null, TaskStatus.Cancelled, TaskStatus.Cancelled)]
    [InlineData(FeatureStatus.Completed, FeatureStatus.InProgress, TaskStatus.Done, TaskStatus.Failed)]
    [InlineData(FeatureStatus.Ready, null, TaskStatus.Done, TaskStatus.Done)]
    public void A_features_status_is_told_from_its_tasks(FeatureStatus now, FeatureStatus? expected, TaskStatus one, TaskStatus two)
    {
        var changes = FeatureProgress.Changes([new Feature { Id = "f1", Status = now }],
        [
            new TaskRecord { FeatureId = "f1", Status = one }, new TaskRecord { FeatureId = "f1", Status = two },
            new TaskRecord { FeatureId = "f9", Status = TaskStatus.Working }, new TaskRecord { Status = TaskStatus.Working }
        ]);

        changes.Select(c => (FeatureStatus?)c.Status).Should().Equal(expected == null ? [] : [expected]);
    }
}
