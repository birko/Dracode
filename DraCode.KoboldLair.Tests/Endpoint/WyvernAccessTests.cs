using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Birko.Security;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Server.Auth;
using DraCode.KoboldLair.Server.Services;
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
/// Who may use each <c>/wyvern</c> command (TASK-344), over the real socket and a real token: a project command answers
/// another owner's project like one that is not there, a change takes its permission, the providers take
/// <c>manage_config</c>, the figures over everyone <c>view_all</c>, and without sign-in the local user keeps them all.
/// Keeper's <c>user_settings</c> tool is held to the same rule as <c>configure_provider</c>.
/// </summary>
public class WyvernAccessTests : IDisposable
{
    private const string Owner = "github:1";
    private const string Stranger = "github:2";
    private const string User = "view_own,manage_projects,execute_agents";
    private const string ReadOnly = "view_own";
    /// <summary>The viewer role's own permissions, whatever they are (TASK-370).</summary>
    private static readonly string Viewer = string.Join(',', KoboldLairPermissionChecker.ExpandRolesToPermissions(["viewer"]));
    private const string Admin = User + ",view_all,manage_users,manage_config";
    private const string ProjectName = "secret-shop";
    private const string Refused = "permission";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kl-wyvern-access", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private async Task<(WebApplicationFactory<Program> Host, string ProjectId)> StartAsync(bool signIn = true)
    {
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = signIn ? "true" : "false",
            ["Authentication:Jwt:Secret"] = "test-secret-key-at-least-32-characters-long-xyz",
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["KoboldLair:ProjectsPath"] = _root,
            // So that a Dragon session can create its agents; nothing here calls the model
            ["KoboldLair:DefaultProvider"] = "test-ollama",
            ["KoboldLair:Providers:0:Name"] = "test-ollama",
            ["KoboldLair:Providers:0:Type"] = "ollama",
            ["KoboldLair:Providers:0:DefaultModel"] = "none",
            ["KoboldLair:Providers:0:RequiresApiKey"] = "false",
            ["KoboldLair:Providers:0:CompatibleAgents:0"] = "all",
            ["KoboldLair:Providers:0:Configuration:baseUrl"] = "http://127.0.0.1:9",
        };
        var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
        var project = new Project { Name = ProjectName, OwnerId = Owner, Status = ProjectStatus.Failed };
        project.Paths.Output = Path.Combine(_root, ProjectName);
        await host.Services.GetRequiredService<IProjectRepository>().AddAsync(project);
        return (host, project.Id);
    }

    private static async Task<WebSocket> ConnectAsync(WebApplicationFactory<Program> host, string path, string? sub, string? scope,
        string? sessionId = null)
    {
        var query = sub == null ? "" : "token=" + host.Services.GetRequiredService<ITokenProvider>().GenerateToken(
            new Dictionary<string, string> { ["sub"] = sub, ["scope"] = scope == "viewer" ? Viewer : scope! }).Token;
        if (sessionId != null) query += (query == "" ? "" : "&") + "sessionId=" + sessionId;
        var uri = new UriBuilder(host.Server.BaseAddress) { Scheme = "ws", Path = path, Query = query }.Uri;
        return await host.Server.CreateWebSocketClient().ConnectAsync(uri, CancellationToken.None);
    }

    private static async Task<JsonElement> ReadAsync(WebSocket socket, Func<JsonElement, bool> match)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer, cts.Token);
                part.MessageType.Should().NotBe(WebSocketMessageType.Close, "the server answers before it closes");
                message.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);
            var json = JsonDocument.Parse(message.ToArray()).RootElement.Clone();
            if (match(json)) return json;
        }
    }

    /// <summary>The reply to one command: its error, or null with its data.</summary>
    private static async Task<(string? Error, string Data)> CommandAsync(WebSocket socket, string command, object? data)
    {
        var id = Guid.NewGuid().ToString("N");
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "command", id, command, data }),
            WebSocketMessageType.Text, true, CancellationToken.None);
        var reply = await ReadAsync(socket, m => m.TryGetProperty("id", out var i) && i.GetString() == id);
        return reply.GetProperty("type").GetString() == "error"
            ? (reply.GetProperty("error").GetString(), "")
            : (null, reply.TryGetProperty("data", out var d) ? d.GetRawText() : "");
    }

    /// <summary>Data every command of a project accepts, whichever of it the command reads.</summary>
    private static object On(string projectId) => new
    {
        projectId, agentType = "kobold", enabled = true, maxParallelKobolds = 1, providerName = "test-ollama",
    };

    private static readonly string[] ProjectReads =
    [
        "get_project_agents", "get_project_config", "get_project_providers", "get_agent_status", "get_project_config_full",
        "get_agent_config", "get_implementation_summary", "get_comparison",
    ];

    private static readonly string[] ProjectChanges =
    [
        "update_project_config", "update_project_providers", "toggle_agent", "update_project_config_full",
        "update_agent_config", "delete_project_config", "retry_analysis",
    ];

    private static readonly string[] ServerWide = ["get_hierarchy", "get_stats", "get_metrics"];

    /// <summary>TASK-399: the dashboard's figures used to fail with an overflow past 2.1 billion tokens.</summary>
    [Fact]
    public async Task The_metrics_add_up_tokens_past_an_ints_range()
    {
        var (host, _) = await StartAsync();
        using var disposed = host;
        foreach (var provider in new[] { "one", "two" })
            await host.Services.GetRequiredService<Birko.AI.Resilience.Services.CostTrackingService>()
                .RecordUsageAsync(new Birko.AI.Resilience.Services.UsageRecord(provider, "m", 1_500_000_000, 0));
        using var admin = await ConnectAsync(host, "/wyvern", "github:9", Admin);

        var (error, data) = await CommandAsync(admin, "get_metrics", new { timeRangeHours = 24 });

        error.Should().BeNull();
        // The summary's and the day's
        System.Text.RegularExpressions.Regex.Count(data, "3000000000").Should().Be(2, data);
    }

    [Fact]
    public async Task Another_owners_project_is_answered_like_one_that_is_not_there()
    {
        var (host, project) = await StartAsync();
        using var disposed = host;
        using var stranger = await ConnectAsync(host, "/wyvern", Stranger, User);
        var before = JsonSerializer.Serialize(host.Services.GetRequiredService<IProjectRepository>().GetById(project)!);

        foreach (var command in ProjectReads.Concat(ProjectChanges))
        {
            var theirs = await CommandAsync(stranger, command, On(project));
            var unknown = await CommandAsync(stranger, command, On("no-such-project"));

            theirs.Error.Should().Be($"Project not found: {project}", command);
            unknown.Error.Should().Be("Project not found: no-such-project", command);
        }

        JsonSerializer.Serialize(host.Services.GetRequiredService<IProjectRepository>().GetById(project)!)
            .Should().Be(before, "nothing of the project changed");
    }

    [Theory]
    [InlineData(Owner, User)]
    [InlineData("github:9", Admin)]
    [InlineData(null, null)]
    public async Task The_owner_an_admin_and_the_local_user_without_sign_in_use_every_project_command(string? sub, string? scope)
    {
        var (host, project) = await StartAsync(signIn: sub != null);
        using var disposed = host;
        using var socket = await ConnectAsync(host, "/wyvern", sub, scope);

        foreach (var command in ProjectReads.Concat(ProjectChanges))
        {
            var (error, _) = await CommandAsync(socket, command, On(project));
            error.Should().BeNull(command);
        }
    }

    [Theory]
    [InlineData(Owner, ReadOnly)]
    [InlineData("github:8", "viewer")]
    public async Task A_caller_who_may_only_look_reads_a_project_and_changes_nothing(string sub, string scope)
    {
        var (host, project) = await StartAsync();
        using var disposed = host;
        using var socket = await ConnectAsync(host, "/wyvern", sub, scope);

        foreach (var command in ProjectReads)
            (await CommandAsync(socket, command, On(project))).Error.Should().BeNull(command);
        foreach (var command in ProjectChanges)
            (await CommandAsync(socket, command, On(project))).Error.Should().Contain(Refused, command);
    }

    [Fact]
    public async Task The_lists_hold_only_the_projects_the_caller_sees()
    {
        var (host, _) = await StartAsync();
        using var __ = host;
        using var owner = await ConnectAsync(host, "/wyvern", Owner, User);
        using var stranger = await ConnectAsync(host, "/wyvern", Stranger, User);
        using var admin = await ConnectAsync(host, "/wyvern", "github:9", Admin);

        foreach (var command in new[] { "get_projects", "get_all_project_configs" })
        {
            (await CommandAsync(owner, command, null)).Data.Should().Contain(ProjectName, command);
            (await CommandAsync(admin, command, null)).Data.Should().Contain(ProjectName, command);
            var theirs = await CommandAsync(stranger, command, null);
            theirs.Error.Should().BeNull(command);
            theirs.Data.Should().NotContain(ProjectName, command);
        }
    }

    [Theory]
    [InlineData(Owner, User, false, false)]
    [InlineData("github:8", "viewer", true, false)]
    [InlineData("github:9", Admin, true, true)]
    [InlineData(null, null, true, true)]
    public async Task Server_wide_figures_take_view_all_and_the_providers_manage_config(string? sub, string? scope, bool figures, bool providers)
    {
        var (host, _) = await StartAsync(signIn: sub != null);
        using var __ = host;
        using var socket = await ConnectAsync(host, "/wyvern", sub, scope);

        foreach (var command in ServerWide)
        {
            var (error, _) = await CommandAsync(socket, command, null);
            if (figures) error.Should().BeNull(command);
            else error.Should().Contain("'view_all' permission", command);
        }

        // A provider that does not exist: a caller let through fails on it, and no settings file is written
        var configure = await CommandAsync(socket, "configure_provider", new { agentType = "kobold", providerName = "no-such-provider" });
        if (providers) configure.Error.Should().NotBeNull().And.NotContain(Refused);
        else configure.Error.Should().Contain("'manage_config' permission");

        (await CommandAsync(socket, "get_providers", null)).Error.Should().BeNull("everyone may see which providers there are");
    }

    [Theory]
    [InlineData(Owner, User, false)]
    [InlineData("github:9", Admin, true)]
    [InlineData(null, null, true)]
    public async Task Keeper_sets_providers_only_for_a_caller_with_manage_config(string? sub, string? scope, bool allowed)
    {
        var (host, _) = await StartAsync(signIn: sub != null);
        using var __ = host;
        using var socket = await ConnectAsync(host, "/dragon", sub, scope);
        await socket.SendAsync(Encoding.UTF8.GetBytes("""{"type":"client_ready"}"""), WebSocketMessageType.Text, true, CancellationToken.None);
        var first = await ReadAsync(socket, m => m.TryGetProperty("sessionId", out var _));
        var session = host.Services.GetRequiredService<DragonService>().GetSession(first.GetProperty("sessionId").GetString()!)!;
        var tool = session.Keeper!.Tools.Single(t => t.Name == "user_settings");

        foreach (var (action, agentType) in new[] { ("set_provider", "kobold"), ("set_kobold_type", "csharp") })
        {
            var reply = await tool.ExecuteAsync("", new Dictionary<string, object>
            {
                ["action"] = action, ["agent_type"] = agentType, ["provider"] = "no-such-provider",
            });
            if (allowed) reply.Should().Contain("no-such-provider").And.NotContain("manage_config");
            else reply.Should().Contain("'manage_config' permission");
        }
        (await tool.ExecuteAsync("", new Dictionary<string, object> { ["action"] = "view" }))
            .Should().Contain("Global Provider Settings", "looking takes no permission");
    }

    /// <summary>A property left out of <c>update_agent_config</c> keeps what is set, null clears it (TASK-383).</summary>
    [Theory]
    [InlineData("""{"model":"new"}""", "first", "new")]
    [InlineData("""{"provider":null}""", null, null)]
    [InlineData("""{"provider":null,"model":"new"}""", null, "new")]
    [InlineData("""{"provider":"second"}""", "second", null)]
    [InlineData("""{"provider":"first"}""", "first", "old")]
    [InlineData("""{"model":null}""", "first", null)]
    [InlineData("""{"enabled":true}""", "first", "old")]
    public async Task Updating_a_projects_agent_sets_what_is_sent(string sent, string? provider, string? model)
    {
        var (host, project) = await StartAsync();
        using var disposed = host;
        using var socket = await ConnectAsync(host, "/wyvern", Owner, User);
        var projects = host.Services.GetRequiredService<IProjectRepository>();
        await projects.SetProjectProviderAsync(project, "wyvern", "first", "old");
        var data = JsonSerializer.Deserialize<Dictionary<string, object?>>(sent)!;
        data["projectId"] = project;
        data["agentType"] = "wyvern";

        (await CommandAsync(socket, "update_agent_config", data)).Error.Should().BeNull();

        var config = projects.GetAgentConfig(project, "wyvern")!;
        config.Provider.Should().Be(provider);
        config.Model.Should().Be(model);
    }

    /// <summary>What <c>/dragon</c> itself takes, and that the token's permissions reach the session's tools (TASK-361).</summary>
    [Theory]
    [InlineData("github:8", "viewer", false, false)]
    [InlineData(Owner, ReadOnly, false, false)]
    [InlineData(Owner, User, true, false)]
    [InlineData("github:9", Admin, true, true)]
    [InlineData(null, null, true, true)]
    public async Task The_dragon_socket_changes_only_what_the_callers_token_allows(string? sub, string? scope, bool changes, bool provider)
    {
        var (host, projectId) = await StartAsync(signIn: sub != null);
        using var disposed = host;
        using var socket = await ConnectAsync(host, "/dragon", sub, scope);
        Task Send(object message) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

        await Send(new { type = "answer_decision", decisionId = "none", answer = "yes" });
        var answered = await ReadAsync(socket, m => m.GetProperty("type").GetString() == "decision_answer_result");
        answered.GetProperty("result").GetString().Should().Be(changes ? "NotFound" : "Failed");
        if (!changes) answered.GetProperty("message").GetString().Should().Contain("'execute_agents' permission");

        var session = host.Services.GetRequiredService<DragonService>().GetSession(answered.GetProperty("sessionId").GetString()!)!;
        var projects = host.Services.GetRequiredService<IProjectRepository>();
        projects.GetById(projectId)!.Status = ProjectStatus.InProgress; // a failed project cannot be paused by anyone
        var paused = await session.Warden!.Tools.Single(t => t.Name == "pause_project")
            .ExecuteAsync("", new Dictionary<string, object> { ["project_name"] = ProjectName });
        if (!changes) paused.Should().Contain("'manage_projects' permission");
        projects.GetById(projectId)!.ExecutionState
            .Should().Be(changes ? ProjectExecutionState.Paused : ProjectExecutionState.Running);

        // No such provider, so nothing is saved in the settings file the test hosts share: the error says who refused
        await Send(new { type = "reload", provider = "no-such-provider" });
        var refusal = await ReadAsync(socket, m => m.GetProperty("type").GetString() == "error");
        (refusal.TryGetProperty("errorType", out var kind) && kind.GetString() == "forbidden").Should().Be(!provider);
        refusal.GetProperty("message").GetString().Should().Contain(provider ? "no-such-provider" : "'manage_config' permission");
    }

    /// <summary>
    /// Seeing every project is no right to change what is kept for one (TASK-370): its conversation and its notifications
    /// are the owner's, or of one who manages projects.
    /// </summary>
    [Theory]
    [InlineData("github:8", "viewer", false)]
    [InlineData("github:9", Admin, true)]
    [InlineData(Owner, ReadOnly, true)]
    public async Task Opening_a_project_in_Dragon_changes_what_is_kept_for_it_only_for_who_may(string sub, string scope, bool may)
    {
        var (host, projectId) = await StartAsync();
        using var disposed = host;
        var folder = host.Services.GetRequiredService<IProjectRepository>().GetById(projectId)!.Paths.Output;
        var histories = host.Services.GetRequiredService<DraCode.KoboldLair.Data.Repositories.Sql.SqlHistoryRepository>();
        var notifications = host.Services.GetRequiredService<ProjectNotificationService>();
        await histories.SaveHistoryAsync(folder, [new SessionMessage("m1", "user_message",
            new Dictionary<string, object> { ["role"] = "user", ["content"] = "the owner's plan" }, DateTime.UtcNow)]);
        var kept = await histories.LoadHistoryJsonAsync(folder);
        notifications.Notify(ProjectName, "feature_branch_ready", "Feature ready");
        using var socket = await ConnectAsync(host, "/dragon", sub, scope);
        Task Send(object message) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

        await Send(new { type = "select_project", projectId });
        var selected = await ReadAsync(socket, m => m.GetProperty("type").GetString() == "project_selected");
        await Send(new { type = "clear_context" });
        await ReadAsync(socket, m => m.GetProperty("type").GetString() == "context_cleared");

        // Saving is not awaited by the socket: what must not happen gets the time in which it otherwise does
        for (var i = 0; i < (may ? 100 : 10) && await histories.LoadHistoryJsonAsync(folder) == kept; i++) await Task.Delay(100);
        ((await histories.LoadHistoryJsonAsync(folder)) == kept).Should().Be(!may);

        // Told to everyone who sees the project, and read by nobody for that (TASK-379)
        var dragon = host.Services.GetRequiredService<DragonService>();
        var session = dragon.GetSession(selected.GetProperty("sessionId").GetString()!)!;
        using var sent = new MemoryStream();
        await dragon.SendPendingNotificationsAsync(WebSocket.CreateFromStream(sent, new WebSocketCreationOptions { IsServer = true }), session);
        Encoding.UTF8.GetString(sent.ToArray()).Should().Contain("Feature ready", "everyone who sees the project is told");
        notifications.GetPendingNotifications(ProjectName).Should().ContainSingle();

        var dismissed = await session.Warden!.Tools.Single(t => t.Name == "view_notifications")
            .ExecuteAsync("", new Dictionary<string, object> { ["action"] = "dismiss_all", ["project"] = ProjectName });
        if (!may) dismissed.Should().Contain("owner");
        notifications.GetPendingNotifications(ProjectName).Should().HaveCount(may ? 0 : 1);
    }

    [Theory]
    [InlineData("github:8", "viewer", false)]
    [InlineData(Stranger, User, false)]
    [InlineData(Owner, ReadOnly, true)]
    [InlineData("github:9", Admin, true)]
    public async Task A_dragon_session_is_stopped_only_by_its_owner_or_an_admin(string sub, string scope, bool may)
    {
        var (host, _) = await StartAsync();
        using var disposed = host;
        using var owners = await ConnectAsync(host, "/dragon", Owner, User);
        var id = await SessionIdAsync(owners);

        host.Services.GetRequiredService<DragonService>().MayControlSession(id, new KoboldCaller(sub,
            (scope == "viewer" ? Viewer : scope).Split(',').Contains("view_all"), null, null)
            { Permissions = (scope == "viewer" ? Viewer : scope).Split(',') }).Should().Be(may);
    }

    [Fact]
    public async Task A_viewer_reads_every_project_over_REST_and_changes_nothing()
    {
        var (host, id) = await StartAsync();
        using var disposed = host;
        var notifications = host.Services.GetRequiredService<ProjectNotificationService>();
        notifications.Notify(ProjectName, "feature_branch_ready", "Feature ready");
        var notification = notifications.GetNotifications(ProjectName).Single().Id;
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", host.Services.GetRequiredService<ITokenProvider>().GenerateToken(
            new Dictionary<string, string> { ["sub"] = "github:8", ["scope"] = Viewer }).Token);

        foreach (var path in new[] { "projects?scope=all", "notifications?scope=all" })
            (await client.GetStringAsync("/api/v1/" + path)).Should().Contain(ProjectName, path);
        foreach (var path in new[] { "whoami", "stats?scope=all", "needs-you?scope=all", "runs?scope=all", $"projects/{id}", $"projects/{id}/tasks",
                     $"projects/{id}/stats", $"projects/{id}/decision-gate", "cost-report", "layouts/current" })
            ((int)(await client.GetAsync("/api/v1/" + path)).StatusCode).Should().BeInRange(200, 204, path);

        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Post, $"notifications/{notification}/read", null),
                     (HttpMethod.Post, "projects", new { name = "mine" }),
                     (HttpMethod.Patch, $"projects/{id}/execution", new { state = "Paused" }),
                     (HttpMethod.Patch, $"projects/{id}/lifecycle", new { enabled = true }),
                     (HttpMethod.Put, $"projects/{id}/specification", new { content = "x" }),
                     (HttpMethod.Delete, $"projects/{id}", null),
                     (HttpMethod.Post, "runs", new { mode = "project", projectId = id }),
                     (HttpMethod.Get, "budgets", null),
                 })
        {
            using var request = new HttpRequestMessage(method, "/api/v1/" + path) { Content = body == null ? null : JsonContent.Create(body) };
            (await client.SendAsync(request)).StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden, $"{method} {path}");
        }
        notifications.GetPendingNotifications(ProjectName).Should().ContainSingle();
    }

    private static async Task<string> SessionIdAsync(WebSocket socket)
    {
        await socket.SendAsync("""{"type":"answer_decision","decisionId":"none","answer":"x"}"""u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
        return (await ReadAsync(socket, m => m.GetProperty("type").GetString() == "decision_answer_result")).GetProperty("sessionId").GetString()!;
    }

    /// <summary>A Dragon session is resumed by its owner only (TASK-345); its id is not enough.</summary>
    [Theory]
    [InlineData(Stranger, User)]
    [InlineData("github:9", Admin)]
    public async Task Another_persons_dragon_session_is_answered_like_an_unknown_one(string sub, string scope)
    {
        var (host, _) = await StartAsync();
        using var disposed = host;
        using var owners = await ConnectAsync(host, "/dragon", Owner, User);
        var id = await SessionIdAsync(owners);
        var dragon = host.Services.GetRequiredService<DragonService>();
        var session = dragon.GetSession(id)!;
        session.LastActivity = DateTime.UtcNow.AddMinutes(-2);
        var active = session.LastActivity;

        using var other = await ConnectAsync(host, "/dragon", sub, scope, id);
        var first = await ReadAsync(other, _ => true);

        first.GetProperty("type").GetString().Should().Be("session_not_found");
        first.GetProperty("reason").GetString().Should().Be("not_found");
        first.GetProperty("newSessionId").GetString().Should().NotBe(id);
        session.OwnerSub.Should().Be(Owner);
        session.IsAdmin.Should().BeFalse();
        session.Permissions.Should().BeEquivalentTo(User.Split(','));
        session.LastActivity.Should().Be(active, "asking does not keep it alive");
        dragon.GetSession(id).Should().BeSameAs(session);
        (await SessionIdAsync(owners)).Should().Be(id, "the owner's connection goes on");

        // An expired one says no more, and is not taken from its owner either
        session.LastActivity = DateTime.UtcNow.AddHours(-1);
        using var later = await ConnectAsync(host, "/dragon", sub, scope, id);
        (await ReadAsync(later, _ => true)).GetProperty("reason").GetString().Should().Be("not_found");
        dragon.GetSession(id).Should().BeSameAs(session);
    }

    [Theory]
    [InlineData(Owner, User)]
    [InlineData(null, null)]
    public async Task The_owner_resumes_the_session(string? sub, string? scope)
    {
        var (host, _) = await StartAsync(signIn: sub != null);
        using var disposed = host;
        string id;
        using (var socket = await ConnectAsync(host, "/dragon", sub, scope))
            id = await SessionIdAsync(socket);

        using var again = await ConnectAsync(host, "/dragon", sub, scope, id);
        var first = await ReadAsync(again, _ => true);

        first.GetProperty("type").GetString().Should().Be("session_resumed");
        first.GetProperty("sessionId").GetString().Should().Be(id);
    }
}
