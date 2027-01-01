using Birko.AI.Resilience.Services;
using Birko.AI.Tools;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Auth;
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

namespace DraCode.KoboldLair.Tests.Endpoint;

/// <summary>
/// Dragon's council reaches only the projects its session's person may see (TASK-360), run through the tools the server
/// gives a session: naming another owner's project, by name or id, is answered word for word like naming one that does not
/// exist, and changes nothing. A name is matched whole (TASK-347).
/// </summary>
public class CouncilAccessTests : IDisposable
{
    private const string Owner = "github:1";
    private const string Stranger = "github:2";
    private const string Name = "secret-shop";
    private const string Unknown = "no-such-app";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kl-council-access", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _host;
    private readonly Project _project;
    private readonly string _failedTask;

    public CouncilAccessTests()
    {
        var config = new Dictionary<string, string?>
        {
            ["KoboldLair:ProjectsPath"] = _root,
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

        var folder = Projects.CreateProjectFolder(Name);
        File.WriteAllText(Path.Combine(folder, "specification.md"), "# hidden-text");
        File.WriteAllText(Path.Combine(folder, "wyrm-recommendation.json"), """{"analysisSummary":"hidden-text"}""");
        Directory.CreateDirectory(Path.Combine(folder, "workspace"));
        File.WriteAllText(Path.Combine(folder, "workspace", "hidden-text.cs"), "// x");
        var tasks = Path.Combine(folder, "tasks", "api-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(tasks)!);
        var tracker = new TaskTracker();
        var failed = tracker.AddTask("[api-1] hidden-text");
        tracker.UpdateTask(failed, TaskStatus.Failed, "coding");
        var blocked = tracker.AddTask("[api-2] hidden-text too");
        tracker.UpdateTask(blocked, TaskStatus.BlockedByFailure, "coding");
        tracker.SaveToFile(tasks);
        _failedTask = failed.Id;

        _project = Projects.RegisterProject(Name, Path.Combine(folder, "specification.md"), Owner);
        _project.Paths.TaskFiles["api"] = tasks;
        _project.Status = ProjectStatus.AwaitingVerification;
        _project.VerificationStatus = VerificationStatus.Failed;
        _project.VerificationReport = "hidden-text";
        Projects.UpdateProject(_project);
    }

    private ProjectService Projects => _host.Services.GetRequiredService<ProjectService>();
    private DragonService Dragon => _host.Services.GetRequiredService<DragonService>();

    public void Dispose()
    {
        try { _host.Dispose(); } catch (AggregateException) { }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private DragonSession Session(string owner, bool admin = false)
    {
        var session = new DragonSession { SessionId = Guid.NewGuid().ToString(), OwnerSub = owner, IsAdmin = admin,
            Permissions = admin ? ["*"] : ["view_own", "manage_projects", "execute_agents"] };
        Dragon.CreateSessionAgents(session);
        return session;
    }

    [Fact]
    public async Task The_project_list_counts_the_features_and_points_out_the_drafts()
    {
        // TASK-386: the file was parsed by hand, so every project showed none
        var folder = Path.GetDirectoryName(_project.Paths.Specification)!;
        await SpecificationService.PersistFeaturesAsync(new Specification
        {
            Name = Name, ProjectFolder = folder,
            Features = [new() { Name = "A" }, new() { Name = "B" }, new() { Name = "C", Status = FeatureStatus.Ready }]
        });
        var list = Session(Owner).Dragon!.Tools.First(t => t.Name == "list_projects");

        (await list.ExecuteAsync("", new())).Should().Contain("3 (2 🆕 pending)").And.Contain("2 draft feature(s) not yet ready");

        File.WriteAllText(Path.Combine(folder, SpecificationService.FeaturesFileName), "{ \"features\": [");
        (await list.ExecuteAsync("", new())).Should().Contain(Name, "an unreadable file does not take the list down");
    }

    [Fact]
    public async Task A_verification_that_gave_up_is_retried_from_the_chat_and_a_skip_names_the_status_it_gives()
    {
        // TASK-397: the retry the report asks for was always refused, and a skip said 'Verified'
        Projects.UpdateProjectStatus(_project.Id, ProjectStatus.Failed, ProjectService.VerificationGaveUpPrefix + "test: no luck");

        (await Run(Session(Owner), "retry_verification", ("action", "run"), ("project", Name))).Should().Contain("triggered");
        Projects.GetProject(_project.Id)!.Status.Should().Be(ProjectStatus.AwaitingVerification);

        (await Run(Session(Owner), "skip_verification", ("project", Name))).Should().Contain("'Completed'").And.NotContain("Verified");
        Projects.GetProject(_project.Id)!.Status.Should().Be(ProjectStatus.Completed);
    }

    [Fact]
    public async Task Approving_names_the_features_left_out_as_drafts()
    {
        // TASK-381: a draft is not built, so the person hears it when they approve
        var folder = Path.GetDirectoryName(_project.Paths.Specification)!;
        await SpecificationService.PersistFeaturesAsync(new Specification
        {
            Name = Name, ProjectFolder = folder, Features = [new() { Name = "Login" }, new() { Name = "Search", Status = FeatureStatus.Ready }]
        });
        Projects.UpdateProjectStatus(_project.Id, ProjectStatus.Prototype);

        var reply = await Run(Session(Owner), "approve_specification", ("project_name", Name), ("confirmation", "yes"));

        reply.Should().Contain("has been approved").And.Contain("NOT built: Login.");
    }

    private static List<Tool> ToolsOf(DragonSession session) => new IEnumerable<Tool>[]
    {
        session.Sage!.Tools, session.Seeker!.Tools, session.Sentinel!.Tools, session.Warden!.Tools, session.Keeper!.Tools,
    }.SelectMany(t => t).ToList();

    private static Task<string> Run(DragonSession session, string tool, params (string Key, object Value)[] input)
    {
        return ToolsOf(session).First(t => t.Name == tool).ExecuteAsync("", input.ToDictionary(i => i.Key, i => i.Value));
    }

    /// <summary>Every council tool that takes a project, with its other arguments; the ones ending a project come last.</summary>
    private static readonly (string Tool, string Key, (string, object)[] More)[] OnAProject =
    [
        ("manage_specification", "name", [("action", "load")]),
        ("manage_specification", "name", [("action", "update"), ("content", "# overwritten")]),
        ("view_specification_history", "name", []),
        ("approve_specification", "project_name", [("confirmation", "yes")]),
        ("git_status", "project_name", [("action", "status")]),
        ("git_diff", "project_name", [("branch_name", "main")]),
        ("git_commit", "project_name", [("message", "x")]),
        ("git_merge", "project_name", [("branch_name", "feature/x")]),
        ("retry_analysis", "project", [("action", "status")]),
        ("retry_analysis", "project", [("action", "retry")]),
        ("agent_status", "project", [("action", "project")]),
        ("retry_failed_task", "project_id", [("action", "retry_all")]),
        ("view_task_details", "project", [("action", "list")]),
        ("project_progress", "project", [("action", "overview")]),
        ("view_workspace", "project", [("action", "tree")]),
        ("view_notifications", "project", [("action", "project")]),
        ("view_notifications", "project", [("action", "dismiss_all")]),
        ("view_analysis", "project", [("action", "summary")]),
        ("batch_task_operations", "project", [("action", "reset_blocked")]),
        ("cancel_task", "project", [("task", "api-2")]),
        ("view_verification_report", "project", []),
        ("retry_verification", "project", [("action", "status")]),
        ("retry_verification", "project", [("action", "run")]),
        ("skip_verification", "project", []),
        ("manage_agents", "project", [("action", "disable"), ("agent_type", "kobold")]),
        ("manage_external_paths", "project", [("action", "list")]),
        ("manage_external_paths", "project", [("action", "add"), ("path", Path.GetTempPath())]),
        ("lifecycle_layer", "project", [("action", "off")]),
        ("decision_gate", "project", [("action", "status")]),
        ("view_cost_report", "project", [("action", "project")]),
        ("pause_project", "project_name", []),
        ("suspend_project", "project_name", []),
        ("resume_project", "project_name", []),
        ("reset_project", "project_name", [("confirm", "yes")]),
        ("cancel_project", "project_name", [("confirmation", "yes")]),
        ("delete_project", "project", [("confirm", "confirmed"), ("delete_files", "true")]),
    ];

    private string State() => System.Text.Json.JsonSerializer.Serialize(Projects.GetProject(_project.Id)!)
        + string.Join("\n", Directory.EnumerateFiles(_project.Paths.Output, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(".git")).Order().Select(f => f + ":" + File.ReadAllText(f)));

    [Fact]
    public async Task Naming_another_owners_project_is_answered_like_naming_none_and_changes_nothing()
    {
        var session = Session(Stranger);
        var before = State();

        foreach (var (tool, key, rest) in OnAProject)
            foreach (var asked in new[] { Name, _project.Id })
            {
                var theirs = await Run(session, tool, [(key, asked), .. rest]);
                var unknown = await Run(session, tool, [(key, Unknown), .. rest]);

                theirs.Replace(asked, Unknown).Should().Be(unknown, $"{tool} {string.Join(' ', rest)} with {asked}");
                theirs.Should().NotContain("hidden-text", tool);
            }

        State().Should().Be(before, "nothing of the project changed");
        Directory.Exists(Path.Combine(_root, Unknown)).Should().BeFalse("asking about an unknown project creates nothing (SH-36)");
        session.CurrentProjectFolder.Should().BeNull();
    }

    [Fact]
    public async Task The_owner_reaches_the_project_with_every_one_of_them()
    {
        var session = Session(Owner);

        foreach (var (tool, key, rest) in OnAProject)
            (await Run(session, tool, [(key, Name), .. rest])).Should()
                .NotContain("not found", tool).And.NotContain("no project named", tool).And.NotContain("does not exist", tool);
    }

    /// <summary>The actions a tool's schema offers; one null for a tool without any.</summary>
    private static string?[] ActionsOf(Tool tool)
    {
        var schema = System.Text.Json.JsonSerializer.SerializeToElement(tool.InputSchema);
        return schema.TryGetProperty("properties", out var properties) && properties.TryGetProperty("action", out var action)
               && action.TryGetProperty("enum", out var values)
            ? values.EnumerateArray().Select(v => v.GetString()).ToArray()
            : [null];
    }

    [Theory]
    [InlineData(Owner, false, "view_own")]
    [InlineData("github:8", true, "view_all")]
    public async Task A_caller_who_may_only_look_changes_nothing_through_any_tool(string sub, bool seesAll, string permission)
    {
        var session = Session(sub, seesAll);
        session.Permissions = [permission];
        // The first load of a specification settles its lasting id (TASK-226), whoever reads it; nothing after it may write
        await Run(session, "manage_specification", ("action", "load"), ("name", Name));
        var before = State();
        var refused = 0;

        foreach (var tool in ToolsOf(session))
            foreach (var action in ActionsOf(tool))
            {
                var input = new Dictionary<string, object>
                {
                    ["project"] = Name, ["project_name"] = Name, ["project_id"] = _project.Id, ["name"] = Name,
                    ["specification_name"] = Name, ["confirmation"] = "yes", ["confirm"] = "yes", ["content"] = "# overwritten",
                    ["task_id"] = _failedTask, ["priority"] = "critical", ["path"] = _root,
                };
                if (action != null) input["action"] = action;
                var reply = await tool.ExecuteAsync("", input);
                var needed = CouncilPermissions.NeededFor(tool.Name, action);
                if (needed != null && needed != permission)
                {
                    reply.Should().Be($"Error: {CouncilPermissions.Refusal(needed)}", $"{tool.Name} {action}");
                    refused++;
                }
                else reply.Should().NotContain("which this user does not have", $"{tool.Name} {action} only reads");

                var after = State();
                var at = after.Zip(before).TakeWhile(p => p.First == p.Second).Count();
                (after == before).Should().BeTrue("{0} changed nothing, but: {1}", $"{tool.Name} {action}", after[Math.Max(0, at - 80)..Math.Min(after.Length, at + 80)]);
            }

        refused.Should().BeGreaterThan(40);
    }

    [Theory]
    [InlineData("cancel_project", null, "manage_projects")]
    [InlineData("git_merge", null, "manage_projects")]
    [InlineData("manage_specification", "update", "manage_projects")]
    [InlineData("set_task_priority", null, "manage_projects")]
    [InlineData("a_tool_nobody_classified", null, "manage_projects")]
    [InlineData("cancel_task", null, "execute_agents")]
    [InlineData("retry_failed_task", "retry", "execute_agents")]
    [InlineData("retry_analysis", "retry", "execute_agents")]
    [InlineData("pending_decisions", "answer", "execute_agents")]
    [InlineData("user_settings", "set_provider", "manage_config")]
    [InlineData("view_notifications", "dismiss", "view_own")]
    [InlineData("manage_specification", "LOAD", null)]
    [InlineData("view_task_details", "list", null)]
    public void A_change_needs_what_it_needs_elsewhere_and_reading_needs_nothing(string tool, string? action, string? permission) =>
        CouncilPermissions.NeededFor(tool, action).Should().Be(permission);

    [Fact]
    public async Task Lists_and_task_ids_reach_only_the_callers_projects()
    {
        var stranger = Session(Stranger);
        var admin = Session("github:9", admin: true);
        (string Tool, string Action)[] lists =
        [
            ("manage_specification", "list"), ("retry_verification", "list"), ("project_progress", "all"),
            ("retry_failed_task", "list"), ("batch_task_operations", "list_blocked"),
        ];
        foreach (var (tool, action) in lists)
        {
            (await Run(stranger, tool, ("action", action))).Should().NotContain(Name, tool).And.NotContain("hidden-text", tool);
            (await Run(admin, tool, ("action", action))).Should().Contain(Name, tool);
        }

        var before = State();
        (await Run(stranger, "set_task_priority", ("task_id", _failedTask), ("priority", "critical"))).Should().Contain("not found");
        (await Run(stranger, "retry_failed_task", ("action", "retry"), ("task_id", _failedTask))).Should().Contain("not found");
        (await Run(stranger, "batch_task_operations", ("action", "reassign"), ("task_id", _failedTask), ("agent_type", "python")))
            .Should().Contain("not found");
        State().Should().Be(before);
    }

    [Fact]
    public async Task The_cost_report_counts_only_the_callers_projects_and_the_budgets_are_an_admins()
    {
        await _host.Services.GetRequiredService<CostTrackingService>().RecordUsageAsync(
            new UsageRecord("test-ollama", "none", 700, 77, ProjectId: _project.Id));

        foreach (var action in new[] { "summary", "daily" })
        {
            (await Run(Session(Stranger), "view_cost_report", ("action", action))).Should().NotContain("777", action);
            (await Run(Session(Owner), "view_cost_report", ("action", action))).Should().Contain("777", action);
            (await Run(Session("github:9", admin: true), "view_cost_report", ("action", action))).Should().Contain("777", action);
        }
        foreach (var action in new[] { "budget", "rate_limits" })
        {
            (await Run(Session(Owner), "view_cost_report", ("action", action))).Should().Contain("only an administrator");
            (await Run(Session("github:9", admin: true), "view_cost_report", ("action", action))).Should().NotContain("only an administrator");
        }
    }

    [Theory]
    [InlineData(Owner)]
    [InlineData(Stranger)]
    public async Task A_new_project_whose_name_only_resembles_another_gets_its_own_folder(string caller)
    {
        var session = Session(caller);

        var reply = await Run(session, "manage_specification", ("action", "create"), ("name", Name + "-admin"),
            ("content", "# Admin shop"), ("lifecycle_layer", true));

        reply.Should().Contain("created successfully");
        (await File.ReadAllTextAsync(Path.Combine(_root, Name + "-admin", "specification.md"))).Should().Be("# Admin shop");
        (await File.ReadAllTextAsync(Path.Combine(_root, Name, "specification.md"))).Should().Be("# hidden-text");
        (await Run(session, "git_status", ("action", "status"), ("project_name", Name + "-admin")))
            .Should().Contain("Branch:", "Sentinel reaches the new project before it is registered");
    }

    [Fact]
    public async Task A_name_another_owner_uses_is_refused_for_a_new_or_imported_project()
    {
        var session = Session(Stranger);
        var before = State();

        (await Run(session, "manage_specification", ("action", "create"), ("name", "Secret Shop"), ("content", "# Mine alone"),
            ("lifecycle_layer", true))).Should().Contain("already taken");
        var source = Directory.CreateDirectory(Path.Combine(_root, "..", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            (await Run(session, "add_existing_project", ("action", "register"), ("path", source), ("name", Name)))
                .Should().Contain("already used by another project");
        }
        finally { Directory.Delete(source); }

        session.CurrentProjectFolder.Should().BeNull("the session never moves into another owner's folder");
        State().Should().Be(before);
    }

    [Fact]
    public async Task Sentinel_works_in_an_imported_projects_own_repository()
    {
        var source = Path.Combine(_root + "-src");
        Directory.CreateDirectory(source);
        try
        {
            await new Birko.VersionControl.Git.GitService().InitAsync(source);
            await File.WriteAllTextAsync(Path.Combine(source, "only-in-source.txt"), "x");
            Projects.RegisterExistingProject("imported", source, Owner);

            (await Run(Session(Owner), "git_status", ("action", "status"), ("project_name", "imported")))
                .Should().Contain("only-in-source.txt");
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal); // git's objects are read-only
            Directory.Delete(source, recursive: true);
        }
    }

    [Fact]
    public async Task A_specification_another_person_or_session_wrote_meanwhile_is_not_picked_up()
    {
        var since = DateTime.UtcNow.AddMinutes(-1);
        string? Found(DragonSession session) => DragonService.FindSpecificationWrittenSince(_root, since, Dragon.FoldersOf(session));
        var session = Session(Stranger);

        Found(session).Should().BeNull("the only new specification is another owner's");
        Found(Session(Owner)).Should().NotBeNull("the owner's own is");

        await Run(session, "manage_specification", ("action", "create"), ("name", "mine"), ("content", "# Mine alone"), ("lifecycle_layer", true));
        Found(session).Should().EndWith(Path.Combine("mine", "specification.md"), "the session created it, registered or not");
        Found(Session("github:3")).Should().BeNull("not yet registered, it is still that session's alone");
    }
}
