using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.Security;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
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

namespace DraCode.KoboldLair.Tests.Endpoint;

/// <summary>
/// The docked Dragon follows the project the person opened (TASK-151, FEATURE-026 D12): <c>select_project</c> makes the
/// project's saved conversation the session's, replays it after <c>project_selected</c>, and a reconnect resumes it.
/// Only the caller's own projects can be selected. With no project, <c>select_home</c> follows the caller's own home
/// conversation (TASK-149), kept apart from every project's.
/// </summary>
public class DragonProjectSocketTests : IDisposable
{
    private const string Secret = "test-secret-key-at-least-32-characters-long-xyz";
    private const string UserA = "11111111-1111-1111-1111-111111111111";
    private const string UserB = "22222222-2222-2222-2222-222222222222";
    private const string OwnerScopes = "view_own,manage_projects,execute_agents";

    private readonly string _projectsPath = Path.Combine(Path.GetTempPath(), "kl-dragon-project", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_projectsPath)) Directory.Delete(_projectsPath, recursive: true); } catch { }
    }

    private WebApplicationFactory<Program> CreateFactory()
    {
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:Jwt:Secret"] = Secret,
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["KoboldLair:ProjectsPath"] = _projectsPath,
            // A provider so a Dragon session can create its agents; nothing reachable answers it, and nothing here asks.
            ["KoboldLair:DefaultProvider"] = "test-ollama",
            ["KoboldLair:Providers:0:Name"] = "test-ollama",
            ["KoboldLair:Providers:0:Type"] = "ollama",
            ["KoboldLair:Providers:0:DefaultModel"] = "none",
            ["KoboldLair:Providers:0:RequiresApiKey"] = "false",
            ["KoboldLair:Providers:0:CompatibleAgents:0"] = "all",
            ["KoboldLair:Providers:0:Configuration:baseUrl"] = "http://127.0.0.1:9",
        };

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
    }

    private static void SafeDispose(WebApplicationFactory<Program> factory)
    {
        try { factory.Dispose(); }
        catch (AggregateException) { }
        catch (OperationCanceledException) { }
    }

    private static string Token(WebApplicationFactory<Program> factory, string sub) =>
        factory.Services.GetRequiredService<ITokenProvider>().GenerateToken(new Dictionary<string, string>
        {
            ["sub"] = sub,
            ["scope"] = OwnerScopes
        }).Token;

    private static async Task<string> CreateProject(WebApplicationFactory<Program> factory, string sub, string name)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/projects")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", Token(factory, sub)) },
            Content = JsonContent.Create(new { name })
        };
        var response = await factory.CreateClient().SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    /// <summary>Save a conversation for the project, where the session's history goes (the SQL history table).</summary>
    private static async Task SaveConversation(WebApplicationFactory<Program> factory, string projectId, params string[] turns)
    {
        var folder = factory.Services.GetRequiredService<ProjectService>().GetProject(projectId)!.Paths.Output;
        var messages = turns.Select((text, i) => i % 2 == 0
            ? new SessionMessage(Guid.NewGuid().ToString(), "user_message",
                new Dictionary<string, object> { ["role"] = "user", ["content"] = text }, DateTime.UtcNow.AddMinutes(i))
            : new SessionMessage(Guid.NewGuid().ToString(), "dragon_message",
                new Dictionary<string, object> { ["type"] = "dragon_message", ["message"] = text }, DateTime.UtcNow.AddMinutes(i)))
            .ToList();
        await factory.Services.GetRequiredService<SqlHistoryRepository>().SaveHistoryAsync(folder, messages);
    }

    private static List<SessionMessage> Turns(params string[] turns) => turns.Select((text, i) => i % 2 == 0
        ? new SessionMessage(Guid.NewGuid().ToString(), "user_message",
            new Dictionary<string, object> { ["role"] = "user", ["content"] = text }, DateTime.UtcNow.AddMinutes(i))
        : new SessionMessage(Guid.NewGuid().ToString(), "dragon_message",
            new Dictionary<string, object> { ["type"] = "dragon_message", ["message"] = text }, DateTime.UtcNow.AddMinutes(i)))
        .ToList();

    private static Task SaveHome(WebApplicationFactory<Program> factory, string sub, params string[] turns) =>
        factory.Services.GetRequiredService<SqlHistoryRepository>().SaveHomeHistoryAsync(sub, Turns(turns));

    private static async Task<List<string>> SavedTexts(Task<string?> load)
    {
        var json = await load;
        return json == null ? new List<string>() : JsonDocument.Parse(json).RootElement.EnumerateArray()
            .Select(m => m.GetProperty("data")).Select(Text).ToList();
    }

    private sealed class Client(WebSocket socket) : IDisposable
    {
        private readonly List<JsonElement> _seen = new();

        public static async Task<Client> ConnectAsync(WebApplicationFactory<Program> factory, string token, string? sessionId = null)
        {
            var query = $"token={token}" + (sessionId == null ? "" : $"&sessionId={sessionId}");
            var uri = new UriBuilder(factory.Server.BaseAddress) { Scheme = "ws", Path = "/dragon", Query = query }.Uri;
            return new Client(await factory.Server.CreateWebSocketClient().ConnectAsync(uri, CancellationToken.None));
        }

        public IReadOnlyList<JsonElement> Seen => _seen;

        public Task SendAsync(object message) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message),
            WebSocketMessageType.Text, true, CancellationToken.None);

        /// <summary>Messages until one matches <paramref name="match"/>; that one, or null after <paramref name="seconds"/>.</summary>
        public async Task<JsonElement?> WaitForAsync(Func<JsonElement, bool> match, int seconds = 10)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            var buffer = new byte[64 * 1024];
            try
            {
                while (true)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await socket.ReceiveAsync(buffer, cts.Token);
                        if (result.MessageType == WebSocketMessageType.Close)
                            return null;
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    var message = JsonDocument.Parse(Encoding.UTF8.GetString(ms.ToArray())).RootElement.Clone();
                    _seen.Add(message);
                    if (match(message))
                        return message;
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        /// <summary>Select the project and collect the replay that follows <c>project_selected</c>.</summary>
        public async Task<(JsonElement Selected, List<string> Replayed)> SelectAsync(string projectId, int expected)
        {
            await SendAsync(new { type = "select_project", projectId });
            var selected = await WaitForAsync(m => Str(m, "type") == "project_selected" && Str(m, "projectId") == projectId);
            selected.Should().NotBeNull("the server answers select_project for the caller's own project");
            var from = _seen.Count;
            for (var i = 0; i < expected; i++)
                (await WaitForAsync(m => Bool(m, "isReplay"))).Should().NotBeNull("each saved message is replayed");
            var replayed = _seen.Skip(from).Where(m => Bool(m, "isReplay")).Select(Text).ToList();
            return (selected!.Value, replayed);
        }

        /// <summary>Go home and collect the replay that follows <c>home_selected</c>.</summary>
        public async Task<(JsonElement Selected, List<string> Replayed)> SelectHomeAsync(int expected)
        {
            await SendAsync(new { type = "select_home" });
            var selected = await WaitForAsync(m => Str(m, "type") == "home_selected");
            selected.Should().NotBeNull("the server answers select_home");
            var from = _seen.Count;
            for (var i = 0; i < expected; i++)
                (await WaitForAsync(m => Bool(m, "isReplay"))).Should().NotBeNull("each saved message is replayed");
            var replayed = _seen.Skip(from).Where(m => Bool(m, "isReplay")).Select(Text).ToList();
            return (selected!.Value, replayed);
        }

        public Task CloseAsync() => socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);

        public void Dispose() => socket.Dispose();
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string Text(JsonElement e) => Str(e, "content") ?? Str(e, "message") ?? "";

    [Fact]
    public async Task The_next_project_of_a_deleted_ones_name_starts_with_none_of_its_conversation_or_notifications()
    {
        // TASK-368
        var factory = CreateFactory();
        try
        {
            var projects = factory.Services.GetRequiredService<ProjectService>();
            var notifications = factory.Services.GetRequiredService<ProjectNotificationService>();
            var shop = await CreateProject(factory, UserA, "Shop");
            await SaveConversation(factory, shop, "A private plan", "Noted.");
            notifications.Notify("Shop", "feature_branch_ready", "A private feature");
            using var open = await Client.ConnectAsync(factory, Token(factory, UserA));
            var (selected, _) = await open.SelectAsync(shop, expected: 2);
            var session = factory.Services.GetRequiredService<DragonService>().GetSession(Str(selected, "sessionId")!)!;

            projects.SetExecutionState(shop, DraCode.KoboldLair.Models.Projects.ProjectExecutionState.Cancelled).Should().BeTrue();
            (await projects.DeleteProjectAsync(shop, deleteFiles: true)).Outcome.Should().Be(ProjectDeletionOutcome.Deleted);
            session.CurrentProjectFolder.Should().BeNull();
            session.MessageHistory.Should().BeEmpty();
            // The session is still open, and what it says is saved nowhere under the project
            await open.SendAsync(new { type = "message", message = "still here" });
            (await open.WaitForAsync(m => Str(m, "type") is "dragon_status" or "dragon_thinking" or "error", 30)).Should().NotBeNull();

            var next = await CreateProject(factory, UserB, "Shop");
            using var other = await Client.ConnectAsync(factory, Token(factory, UserB));
            var (opened, _) = await other.SelectAsync(next, expected: 0);
            opened.GetProperty("messageCount").GetInt32().Should().Be(0);
            notifications.GetNotifications("Shop").Should().BeEmpty();
        }
        finally { SafeDispose(factory); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reset_keeps_the_conversation_only_when_asked_to(bool keep)
    {
        // TASK-368
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            await SaveConversation(factory, shop, "Build a shop", "Noted.");
            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));
            var (selected, _) = await client.SelectAsync(shop, expected: 2);
            var session = factory.Services.GetRequiredService<DragonService>().GetSession(Str(selected, "sessionId")!)!;
            var folder = session.CurrentProjectFolder!;

            (await factory.Services.GetRequiredService<ProjectService>().ResetProjectAsync(shop, keep)).Success.Should().BeTrue();

            session.CurrentProjectFolder.Should().Be(folder, "the project is still there");
            session.MessageHistory.Should().HaveCount(keep ? 2 : 0);
            (await SavedTexts(factory.Services.GetRequiredService<SqlHistoryRepository>().LoadHistoryJsonAsync(folder)))
                .Should().HaveCount(keep ? 2 : 0);
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task Selecting_a_project_replays_its_conversation_and_switching_replays_the_other_ones()
    {
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var blog = await CreateProject(factory, UserA, "Blog");
            await SaveConversation(factory, shop, "Build a shop", "Which payment provider?", "Stripe", "Noted: Stripe.");
            await SaveConversation(factory, blog, "Build a blog", "Static or dynamic?");

            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));

            var (selected, replayed) = await client.SelectAsync(shop, expected: 4);
            Str(selected, "projectName").Should().Be("Shop");
            selected.GetProperty("messageCount").GetInt32().Should().Be(4);
            replayed.Should().Equal("Build a shop", "Which payment provider?", "Stripe", "Noted: Stripe.");

            (selected, replayed) = await client.SelectAsync(blog, expected: 2);
            Str(selected, "projectName").Should().Be("Blog");
            replayed.Should().Equal("Build a blog", "Static or dynamic?");

            (_, replayed) = await client.SelectAsync(shop, expected: 4);
            replayed.Should().Equal("Build a shop", "Which payment provider?", "Stripe", "Noted: Stripe.");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task Dragons_outside_folders_are_the_open_projects_own_and_follow_a_revoke()
    {
        // TASK-364
        var granted = Path.Combine(_projectsPath, "outside");
        Directory.CreateDirectory(granted);
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var blog = await CreateProject(factory, UserA, "Blog");
            var repository = factory.Services.GetRequiredService<DraCode.KoboldLair.Data.Repositories.IProjectRepository>();
            await repository.AddAllowedExternalPathAsync(shop, granted);
            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));
            var (selected, _) = await client.SelectAsync(shop, expected: 0);
            var session = factory.Services.GetRequiredService<DragonService>().GetSession(Str(selected, "sessionId")!)!;
            List<string> Open() => session.Dragon!.Options.AllowedExternalPaths;
            Open().Should().Equal(granted);

            await client.SelectAsync(blog, expected: 0);
            Open().Should().BeEmpty("the other project's grant does not come along");

            await client.SelectAsync(shop, expected: 0);
            Open().Should().Equal(granted);
            await repository.SetSandboxModeAsync(shop, "strict");
            await client.SelectAsync(shop, expected: 0);
            Open().Should().BeEmpty("strict opens no granted path");

            await repository.SetSandboxModeAsync(shop, "relaxed");
            await client.SelectAsync(shop, expected: 0);
            // Revoked elsewhere, written with a separator at the end; the open session's next turn no longer has it
            (await repository.RemoveAllowedExternalPathAsync(shop, granted + Path.DirectorySeparatorChar)).Should().BeTrue();
            await client.SendAsync(new { type = "message", message = "hello" });
            (await client.WaitForAsync(m => Str(m, "type") is "dragon_thinking" or "dragon_status" or "error" or "dragon_message", 30)).Should().NotBeNull();
            for (var i = 0; i < 100 && Open().Count > 0; i++) await Task.Delay(50);
            Open().Should().BeEmpty();
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task Client_ready_after_selecting_a_project_asks_for_decisions_and_does_not_wake_Dragon()
    {
        // TASK-160: the web dock sends client_ready after project_selected for its decision cards. With the welcome
        // already settled by the selected conversation, it once fell through to the chat and queued an empty message.
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            await SaveConversation(factory, shop, "Build a shop", "Which payment provider?");
            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));
            await client.SelectAsync(shop, expected: 2);

            await client.SendAsync(new { type = "client_ready" });

            var woke = await client.WaitForAsync(m => Str(m, "type") is "dragon_typing" or "dragon_thinking" or "dragon_message" or "error"
                || (Str(m, "type") == "user_message" && !Bool(m, "isReplay")), seconds: 3);
            woke.Should().BeNull("client_ready is not a message to Dragon");
            var folder = factory.Services.GetRequiredService<ProjectService>().GetProject(shop)!.Paths.Output;
            var saved = await factory.Services.GetRequiredService<SqlHistoryRepository>().LoadHistoryJsonAsync(folder);
            JsonDocument.Parse(saved!).RootElement.GetArrayLength().Should().Be(2, "nothing was added to the conversation");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task Another_users_project_cannot_be_selected()
    {
        var factory = CreateFactory();
        try
        {
            var theirs = await CreateProject(factory, UserB, "Secret");
            await SaveConversation(factory, theirs, "B's private plan", "Understood.");

            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));
            await client.SendAsync(new { type = "select_project", projectId = theirs });

            var error = await client.WaitForAsync(m => Str(m, "type") == "error" || Str(m, "type") == "project_selected");
            error.Should().NotBeNull();
            Str(error!.Value, "type").Should().Be("error");
            Str(error.Value, "errorType").Should().Be("project_not_found");
            client.Seen.Select(Text).Should().NotContain("B's private plan");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task A_reconnect_resumes_the_session_with_the_selected_projects_conversation()
    {
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            await SaveConversation(factory, shop, "Build a shop", "Which payment provider?");
            var token = Token(factory, UserA);

            string sessionId;
            using (var first = await Client.ConnectAsync(factory, token))
            {
                var (selected, _) = await first.SelectAsync(shop, expected: 2);
                sessionId = Str(selected, "sessionId")!;
            }

            using var second = await Client.ConnectAsync(factory, token, sessionId);
            var resumed = await second.WaitForAsync(m => Str(m, "type") == "session_resumed");
            resumed.Should().NotBeNull("a reconnect with the session id resumes it");
            for (var i = 0; i < 2; i++)
                (await second.WaitForAsync(m => Bool(m, "isReplay") && Str(m, "type") != "session_resumed")).Should().NotBeNull();
            second.Seen.Where(m => Bool(m, "isReplay")).Select(Text).Should().ContainInOrder("Build a shop", "Which payment provider?");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task Going_home_replays_the_callers_own_home_conversation()
    {
        var factory = CreateFactory();
        try
        {
            await SaveHome(factory, UserA, "I want a shop", "What will it sell?");
            await SaveHome(factory, UserB, "B's home idea", "Tell me more.");

            using var a = await Client.ConnectAsync(factory, Token(factory, UserA));
            var (selected, replayed) = await a.SelectHomeAsync(expected: 2);
            selected.GetProperty("messageCount").GetInt32().Should().Be(2);
            replayed.Should().Equal("I want a shop", "What will it sell?");

            using var b = await Client.ConnectAsync(factory, Token(factory, UserB));
            (_, replayed) = await b.SelectHomeAsync(expected: 2);
            replayed.Should().Equal("B's home idea", "Tell me more.");
            b.Seen.Select(Text).Should().NotContain("I want a shop");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task An_empty_home_conversation_starts_with_Dragons_welcome()
    {
        var factory = CreateFactory();
        try
        {
            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));
            var (selected, replayed) = await client.SelectHomeAsync(expected: 0);
            selected.GetProperty("messageCount").GetInt32().Should().Be(0);
            replayed.Should().BeEmpty();

            // No LLM answers here, so the welcome comes back as the error Dragon could not start with; either is the first message
            var first = await client.WaitForAsync(m => Str(m, "type") is "dragon_message" or "error", seconds: 120);
            first.Should().NotBeNull("an empty home conversation is opened by Dragon");
            await WaitUntil(async () => (await SavedTexts(factory.Services.GetRequiredService<SqlHistoryRepository>()
                .LoadHomeHistoryJsonAsync(UserA))).Count == 1);
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task A_message_at_home_is_kept_as_the_home_conversation_and_not_the_project_left()
    {
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            await SaveConversation(factory, shop, "Build a shop", "Which payment provider?");
            await SaveHome(factory, UserA, "Hello", "Hi, what shall we build?");
            var history = factory.Services.GetRequiredService<SqlHistoryRepository>();
            var shopFolder = factory.Services.GetRequiredService<ProjectService>().GetProject(shop)!.Paths.Output;

            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));
            await client.SelectAsync(shop, expected: 2);
            var (_, replayed) = await client.SelectHomeAsync(expected: 2);
            replayed.Should().Equal("Hello", "Hi, what shall we build?");

            // Back in the project: its own conversation, without the home one; then home again
            (_, replayed) = await client.SelectAsync(shop, expected: 2);
            replayed.Should().Equal("Build a shop", "Which payment provider?");
            (_, replayed) = await client.SelectHomeAsync(expected: 2);
            replayed.Should().Equal("Hello", "Hi, what shall we build?");

            // (No LLM answers here, so the message is the last thing this test sends: a switch would wait for its request.)
            await client.SendAsync(new { type = "message", message = "Start a blog" });
            await WaitUntil(async () => (await SavedTexts(history.LoadHomeHistoryJsonAsync(UserA))).Contains("Start a blog"));
            (await SavedTexts(history.LoadHistoryJsonAsync(shopFolder))).Should().Equal("Build a shop", "Which payment provider?");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task A_project_the_home_chat_loads_leaves_the_home_conversation_as_it_is()
    {
        // Found in TASK-149's human test: Sage loading one project and then another from the home chat went through the
        // chat-driven switch, which cleared the session history, and the next message saved that over the home conversation.
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var blog = await CreateProject(factory, UserA, "Blog");
            await SaveConversation(factory, shop, "Build a shop", "Which payment provider?");
            var projects = factory.Services.GetRequiredService<ProjectService>();
            var dragon = factory.Services.GetRequiredService<DragonService>();
            var session = new DragonSession { SessionId = "s-home", OwnerSub = UserA, Home = true };
            session.MessageHistory.AddRange(Turns("I want a shop", "What will it sell?"));

            await dragon.OnProjectLoadedAsync(session, projects.GetProject(blog)!.Paths.Output);
            await dragon.OnProjectLoadedAsync(session, projects.GetProject(shop)!.Paths.Output);

            session.MessageHistory.Select(m => Text(JsonSerializer.SerializeToElement(m.Data))).Should()
                .Equal("I want a shop", "What will it sell?");
            session.CurrentProjectFolder.Should().Be(projects.GetProject(shop)!.Paths.Output, "Dragon still works in the loaded project");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task A_new_spec_gets_its_own_folder_after_Dragon_loaded_another_project()
    {
        // TASK-186: Sage's create resolved to the session's folder whenever one was set, so after loading a project
        // every new spec was aimed at that project's folder and refused as "already exists".
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var dragon = factory.Services.GetRequiredService<DragonService>();
            var shopFolder = factory.Services.GetRequiredService<ProjectService>().GetProject(shop)!.Paths.Output;
            Directory.CreateDirectory(shopFolder);
            var shopSpec = Path.Combine(shopFolder, "specification.md");
            await File.WriteAllTextAsync(shopSpec, "# Shop");
            var session = new DragonSession { SessionId = "s-1", OwnerSub = UserA, CurrentProjectFolder = shopFolder };

            var folder = dragon.ResolveProjectFolder(session, "todo186");

            Path.GetFullPath(folder).Should().NotBe(Path.GetFullPath(shopFolder));
            Path.GetFileName(folder.TrimEnd('/', '\\')).Should().Be("todo186");
            File.Exists(Path.Combine(folder, "specification.md")).Should().BeFalse("the new project has no spec yet");
            (await File.ReadAllTextAsync(shopSpec)).Should().Be("# Shop");

            // The loaded project's own name still resolves to it, so create answers "use update"
            Path.GetFullPath(dragon.ResolveProjectFolder(session, "Shop")).Should().Be(Path.GetFullPath(shopFolder));
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task An_imported_project_waiting_for_its_spec_gets_it_in_its_own_folder()
    {
        var factory = CreateFactory();
        try
        {
            var dragon = factory.Services.GetRequiredService<DragonService>();
            var imported = Path.Combine(_projectsPath, "imported-src");
            Directory.CreateDirectory(imported);
            var session = new DragonSession { SessionId = "s-2", OwnerSub = UserA, CurrentProjectFolder = imported };

            dragon.ResolveProjectFolder(session, "My App").Should().Be(imported);
        }
        finally { SafeDispose(factory); }
        await Task.CompletedTask;
    }

    private sealed class NoCallsProvider : ILlmProvider
    {
        public string Name => "none";
        public Action<string, string>? MessageCallback { get; set; }
        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static List<string> ContextTexts(DragonAgent dragon) =>
        dragon.Conversation.Select(m => m.Content as string ?? "").ToList();

    [Fact]
    public async Task After_a_switch_made_from_the_chat_Dragon_holds_only_the_new_projects_conversation()
    {
        // TASK-180: the chat route (Dragon's spec tool loading another project) set a flag nothing read, so Dragon's
        // LLM context kept the old project's exchange after the switch.
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var blog = await CreateProject(factory, UserA, "Blog");
            await SaveConversation(factory, shop, "Build a shop", "Which payment provider?");
            await SaveConversation(factory, blog, "Build a blog", "Static or dynamic?");
            var projects = factory.Services.GetRequiredService<ProjectService>();
            var service = factory.Services.GetRequiredService<DragonService>();
            var dragon = new DragonAgent(new NoCallsProvider(), new AgentOptions { Verbose = false });
            var session = new DragonSession
            {
                SessionId = "s-chat", OwnerSub = UserA, Dragon = dragon,
                CurrentProjectFolder = projects.GetProject(shop)!.Paths.Output
            };
            session.MessageHistory.AddRange(Turns("Build a shop", "Which payment provider?"));
            dragon.RestoreContext([("user", "Build a shop"), ("assistant", "Which payment provider?")]);

            // The request: the user asks for the blog, Dragon's tool loads it, Dragon replies
            await service.OnProjectLoadedAsync(session, projects.GetProject(blog)!.Paths.Output);
            dragon.RestoreContext([("user", "Open the blog"), ("assistant", "Here is the blog.")]); // Dragon's own write-back
            session.MessageHistory.Add(Turns("x", "Here is the blog.")[1]);
            service.ApplyPendingContextReset(session);

            var context = ContextTexts(dragon);
            context.Should().NotContain("Build a shop").And.NotContain("Which payment provider?");
            // The blog's conversation, its last Dragon turn joined with the reply that announced the switch
            context.Should().HaveCount(2);
            context[0].Should().Be("Build a blog");
            context[1].Should().StartWith("Static or dynamic?").And.Contain("Here is the blog.");
            session.PendingContextReset.Should().BeFalse("the reset is consumed");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task The_chat_route_keys_a_project_by_the_folder_select_project_uses()
    {
        var factory = CreateFactory();
        try
        {
            var blog = await CreateProject(factory, UserA, "Blog");
            var projects = factory.Services.GetRequiredService<ProjectService>();
            var service = factory.Services.GetRequiredService<DragonService>();
            var output = projects.GetProject(blog)!.Paths.Output;
            var session = new DragonSession { SessionId = "s-key", OwnerSub = UserA };

            // The spec tool may name the folder another way: here with a trailing separator and in another case
            await service.OnProjectLoadedAsync(session, output.ToUpperInvariant() + Path.DirectorySeparatorChar);

            session.CurrentProjectFolder.Should().Be(output);
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task In_a_workspace_a_project_loaded_from_the_chat_is_offered_and_the_session_stays()
    {
        // TASK-190 (decided: ask, and stay until the person agrees). Before, the chat-driven load moved the session to
        // the other project while the web dock kept showing the opened one.
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var blog = await CreateProject(factory, UserA, "Blog");
            await SaveConversation(factory, shop, "Build a shop", "Which payment provider?");
            await SaveConversation(factory, blog, "Build a blog", "Static or dynamic?");
            var projects = factory.Services.GetRequiredService<ProjectService>();
            var service = factory.Services.GetRequiredService<DragonService>();
            var shopFolder = projects.GetProject(shop)!.Paths.Output;

            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));
            var (selected, _) = await client.SelectAsync(shop, expected: 2);
            var session = service.GetSession(Str(selected, "sessionId")!)!;
            var contextBefore = ContextTexts(session.Dragon!);

            await service.OnProjectLoadedAsync(session, projects.GetProject(blog)!.Paths.Output);

            var offer = await client.WaitForAsync(m => Str(m, "type") == "project_switch_offered");
            offer.Should().NotBeNull("the dock is offered the project Dragon loaded");
            Str(offer!.Value, "projectId").Should().Be(blog);
            Str(offer.Value, "projectName").Should().Be("Blog");
            session.CurrentProjectFolder.Should().Be(shopFolder, "the session stays on the project the person opened");
            session.PendingContextReset.Should().BeFalse();
            session.MessageHistory.Select(m => Text(JsonSerializer.SerializeToElement(m.Data))).Should()
                .Equal("Build a shop", "Which payment provider?");
            ContextTexts(session.Dragon!).Should().Equal(contextBefore);

            // Accepting is the client's own select_project: Dragon then follows with the blog's conversation
            var (_, replayed) = await client.SelectAsync(blog, expected: 2);
            replayed.Should().Equal("Build a blog", "Static or dynamic?");
            session.CurrentProjectFolder.Should().Be(projects.GetProject(blog)!.Paths.Output);
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task A_project_the_caller_cannot_see_is_not_offered()
    {
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var theirs = await CreateProject(factory, UserB, "Secret");
            var projects = factory.Services.GetRequiredService<ProjectService>();
            var service = factory.Services.GetRequiredService<DragonService>();

            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));
            var (selected, _) = await client.SelectAsync(shop, expected: 0);
            var session = service.GetSession(Str(selected, "sessionId")!)!;

            await service.OnProjectLoadedAsync(session, projects.GetProject(theirs)!.Paths.Output);

            (await client.WaitForAsync(m => Str(m, "type") == "project_switch_offered", seconds: 3)).Should().BeNull();
            session.CurrentProjectFolder.Should().Be(projects.GetProject(shop)!.Paths.Output);
        }
        finally { SafeDispose(factory); }
    }

    private static async Task<string> Register(DragonSession session, string name, string path) =>
        await session.Seeker!.Tools.Single(t => t.Name == "add_existing_project").ExecuteAsync("",
            new Dictionary<string, object> { ["action"] = "register", ["name"] = name, ["path"] = path });

    private static List<string> Conversation(DragonSession session) =>
        session.MessageHistory.Select(m => Text(JsonSerializer.SerializeToElement(m.Data))).ToList();

    // --- TASK-379: a session moves to another project one way only, and keeps its connection and its folders ---

    [Fact]
    public async Task In_a_workspace_an_import_or_another_projects_name_offers_the_switch_and_moves_nothing()
    {
        var code = Path.Combine(_projectsPath, "code");
        Directory.CreateDirectory(code);
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var blog = await CreateProject(factory, UserA, "Blog");
            await SaveConversation(factory, shop, "Build a shop", "Which payment provider?");
            var projects = factory.Services.GetRequiredService<ProjectService>();
            var service = factory.Services.GetRequiredService<DragonService>();
            var (shopFolder, blogFolder) = (projects.GetProject(shop)!.Paths.Output, projects.GetProject(blog)!.Paths.Output);
            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));
            var (selected, _) = await client.SelectAsync(shop, expected: 2);
            var session = service.GetSession(Str(selected, "sessionId")!)!;

            service.ResolveProjectFolder(session, "Blog").Should().Be(blogFolder,
                "a name another project has is that project's, also while the open one has no specification");
            session.CurrentProjectFolder.Should().Be(shopFolder);

            (await Register(session, "Imported", code)).Should().Contain("registered");

            var offer = await client.WaitForAsync(m => Str(m, "type") == "project_switch_offered");
            offer.Should().NotBeNull();
            Str(offer!.Value, "projectName").Should().Be("Imported");
            session.CurrentProjectFolder.Should().Be(shopFolder);
            Conversation(session).Should().Equal("Build a shop", "Which payment provider?");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task An_import_answering_a_known_project_from_a_chat_takes_up_that_projects_conversation()
    {
        var code = Path.Combine(_projectsPath, "code");
        Directory.CreateDirectory(code);
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var projects = factory.Services.GetRequiredService<ProjectService>();
            var imported = projects.RegisterExistingProject("Imported", code, UserA)!;
            await SaveConversation(factory, imported, "The old code", "I read it.");
            var service = factory.Services.GetRequiredService<DragonService>();
            var session = new DragonSession { SessionId = "s-imp", OwnerSub = UserA, Permissions = OwnerScopes.Split(','), CurrentProjectFolder = projects.GetProject(shop)!.Paths.Output };
            session.MessageHistory.AddRange(Turns("Build a shop", "Which payment provider?"));
            service.CreateSessionAgents(session);

            (await Register(session, "Imported", code)).Should().Contain("registered");

            session.CurrentProjectFolder.Should().Be(projects.GetProject(imported)!.Paths.Output);
            Conversation(session).Should().Equal("The old code", "I read it.");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task A_specification_written_for_another_project_from_a_chat_leaves_that_projects_conversation()
    {
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var blog = await CreateProject(factory, UserA, "Blog");
            await SaveConversation(factory, blog, "Build a blog", "Static or dynamic?");
            var projects = factory.Services.GetRequiredService<ProjectService>();
            var service = factory.Services.GetRequiredService<DragonService>();
            var blogFolder = projects.GetProject(blog)!.Paths.Output;
            var session = new DragonSession { SessionId = "s-spec", OwnerSub = UserA, Permissions = OwnerScopes.Split(','), CurrentProjectFolder = projects.GetProject(shop)!.Paths.Output };
            session.MessageHistory.AddRange(Turns("Build a shop", "Which payment provider?"));
            var before = DateTime.UtcNow.AddSeconds(-1);
            Directory.CreateDirectory(blogFolder);
            await File.WriteAllTextAsync(Path.Combine(blogFolder, "specification.md"), "# Blog");

            using var sent = new MemoryStream();
            await service.CheckForNewSpecifications(WebSocket.CreateFromStream(sent, new WebSocketCreationOptions { IsServer = true }), session, before);

            session.CurrentProjectFolder.Should().Be(blogFolder);
            Conversation(session).Should().StartWith(["Build a blog", "Static or dynamic?"]).And.NotContain("Build a shop");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task The_first_project_a_chat_loads_keeps_its_saved_conversation_before_what_was_said()
    {
        var factory = CreateFactory();
        try
        {
            var blog = await CreateProject(factory, UserA, "Blog");
            await SaveConversation(factory, blog, "Build a blog", "Static or dynamic?");
            var service = factory.Services.GetRequiredService<DragonService>();
            var session = new DragonSession { SessionId = "s-first", OwnerSub = UserA };
            session.MessageHistory.AddRange(Turns("Open my blog"));

            await service.OnProjectLoadedAsync(session, factory.Services.GetRequiredService<ProjectService>().GetProject(blog)!.Paths.Output);

            Conversation(session).Should().Equal("Build a blog", "Static or dynamic?", "Open my blog");
            session.PendingContextReset.Should().BeFalse("the chat goes on");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task After_a_reconnect_what_Dragon_reports_goes_to_the_new_connection()
    {
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var token = Token(factory, UserA);
            var service = factory.Services.GetRequiredService<DragonService>();
            using var first = await Client.ConnectAsync(factory, token);
            var (selected, _) = await first.SelectAsync(shop, expected: 0);
            var session = service.GetSession(Str(selected, "sessionId")!)!;

            // The new connection is there before the server hears the old one is gone
            using var second = await Client.ConnectAsync(factory, token, session.SessionId);
            (await second.WaitForAsync(m => Str(m, "type") == "session_resumed")).Should().NotBeNull();
            await first.CloseAsync();
            await Task.Delay(300);

            var send = typeof(Birko.AI.Agents.Agent).GetMethod("SendMessage",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            send.Invoke(session.Dragon, ["assistant_stream", "Hello again"]);
            send.Invoke(session.Sage, ["info", "Reading the specification"]);

            (await second.WaitForAsync(m => Str(m, "chunk") == "Hello again")).Should().NotBeNull();
            (await second.WaitForAsync(m => Str(m, "agent") == "Sage")).Should().NotBeNull();
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task Opening_a_project_or_coming_back_to_it_tells_its_unread_notifications_and_leaves_them_unread()
    {
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            var notifications = factory.Services.GetRequiredService<ProjectNotificationService>();
            notifications.Notify("Shop", "feature_branch_ready", "Checkout is ready to merge");
            var token = Token(factory, UserA);
            string sessionId;
            using (var client = await Client.ConnectAsync(factory, token))
            {
                var (selected, _) = await client.SelectAsync(shop, expected: 0);
                sessionId = Str(selected, "sessionId")!;
                (await client.WaitForAsync(m => Str(m, "message") == "Checkout is ready to merge")).Should().NotBeNull();
            }
            notifications.Notify("Shop", "feature_branch_ready", "Search is ready to merge");

            using var back = await Client.ConnectAsync(factory, token, sessionId);
            (await back.WaitForAsync(m => Str(m, "message") == "Search is ready to merge")).Should().NotBeNull();

            notifications.GetPendingNotifications("Shop").Should().HaveCount(2, "telling is not reading: Needs you still lists them");
            Conversation(factory.Services.GetRequiredService<DragonService>().GetSession(sessionId)!)
                .Should().NotContain("Checkout is ready to merge", "it is no part of the conversation");
        }
        finally { SafeDispose(factory); }
    }

    [Fact]
    public async Task A_reload_keeps_Dragon_in_the_open_projects_folder()
    {
        var factory = CreateFactory();
        try
        {
            var shop = await CreateProject(factory, UserA, "Shop");
            using var client = await Client.ConnectAsync(factory, Token(factory, UserA));
            var (selected, _) = await client.SelectAsync(shop, expected: 0);
            var session = factory.Services.GetRequiredService<DragonService>().GetSession(Str(selected, "sessionId")!)!;
            var before = session.Dragon;

            await client.SendAsync(new { type = "reload" });
            await WaitUntil(() => Task.FromResult(session.Dragon != before && session.Dragon!.Options.WorkingDirectory == session.CurrentProjectFolder));
        }
        finally { SafeDispose(factory); }
    }

    private static async Task WaitUntil(Func<Task<bool>> condition, int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            DateTime.UtcNow.Should().BeBefore(until, "the condition should hold within {0} s", seconds);
            await Task.Delay(100);
        }
    }
}
