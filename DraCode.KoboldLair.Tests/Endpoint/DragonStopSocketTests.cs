using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Birko.Security;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Server.Models.Dragon;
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
/// The dock's Stop (TASK-250), over the real /dragon socket: <c>stop_reply</c> ends the session's running reply, the
/// person gets Dragon's "Stopped by you before answering." with a receipt, and the saved conversation keeps their message
/// and that note. The model is a server that accepts the call and never answers, so the reply runs until stopped.
/// </summary>
public class DragonStopSocketTests : IDisposable
{
    private const string Secret = "test-secret-key-at-least-32-characters-long-xyz";
    private const string User = "11111111-1111-1111-1111-111111111111";
    private readonly string _projectsPath = Path.Combine(Path.GetTempPath(), "kl-dragon-stop", Guid.NewGuid().ToString("N"));
    private readonly TcpListener _silentModel = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _held = new();

    public DragonStopSocketTests()
    {
        _silentModel.Start();
        _ = AcceptSilentlyAsync();
    }

    /// <summary>Accepts every connection and never answers, so a model call hangs until it is cancelled.</summary>
    private async Task AcceptSilentlyAsync()
    {
        try
        {
            while (true)
            {
                var client = await _silentModel.AcceptTcpClientAsync();
                lock (_held) _held.Add(client);
            }
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        _silentModel.Stop();
        lock (_held) foreach (var c in _held) c.Dispose();
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_projectsPath)) Directory.Delete(_projectsPath, recursive: true); } catch { }
    }

    private WebApplicationFactory<Program> CreateFactory(int timeoutSeconds = 600) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:Jwt:Secret"] = Secret,
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["KoboldLair:ProjectsPath"] = _projectsPath,
            ["KoboldLair:Limits:DragonRequestTimeoutSeconds"] = timeoutSeconds.ToString(),
            ["KoboldLair:DefaultProvider"] = "silent",
            ["KoboldLair:Providers:0:Name"] = "silent",
            ["KoboldLair:Providers:0:Type"] = "ollama",
            ["KoboldLair:Providers:0:DefaultModel"] = "none",
            ["KoboldLair:Providers:0:RequiresApiKey"] = "false",
            ["KoboldLair:Providers:0:CompatibleAgents:0"] = "all",
            ["KoboldLair:Providers:0:Configuration:baseUrl"] = $"http://127.0.0.1:{((IPEndPoint)_silentModel.LocalEndpoint).Port}",
        }));
        builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
    });

    private static async Task<JsonElement?> WaitForAsync(WebSocket socket, Func<JsonElement, bool> match, int seconds = 20)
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
                    if (result.MessageType == WebSocketMessageType.Close) return null;
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                var message = JsonDocument.Parse(Encoding.UTF8.GetString(ms.ToArray())).RootElement.Clone();
                if (match(message)) return message;
            }
        }
        catch (OperationCanceledException) { return null; }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static Task SendAsync(WebSocket socket, object message) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<WebSocket> ConnectHomeAsync(WebApplicationFactory<Program> factory)
    {
        var token = factory.Services.GetRequiredService<ITokenProvider>().GenerateToken(new Dictionary<string, string>
        {
            ["sub"] = User, ["scope"] = "view_own,manage_projects,execute_agents"
        }).Token;
        var uri = new UriBuilder(factory.Server.BaseAddress) { Scheme = "ws", Path = "/dragon", Query = $"token={token}" }.Uri;
        var socket = await factory.Server.CreateWebSocketClient().ConnectAsync(uri, CancellationToken.None);
        await factory.Services.GetRequiredService<SqlHistoryRepository>().SaveHomeHistoryAsync(User, new List<SessionMessage>
        {
            new(Guid.NewGuid().ToString(), "user_message", new Dictionary<string, object> { ["role"] = "user", ["content"] = "Hello" }, DateTime.UtcNow.AddMinutes(-2)),
            new(Guid.NewGuid().ToString(), "dragon_message", new Dictionary<string, object> { ["type"] = "dragon_message", ["message"] = "Hi" }, DateTime.UtcNow.AddMinutes(-1)),
        });
        await SendAsync(socket, new { type = "select_home" });
        (await WaitForAsync(socket, m => Str(m, "type") == "home_selected")).Should().NotBeNull();
        return socket;
    }

    [Fact]
    public async Task A_reply_past_its_time_limit_reports_the_receipt_of_what_ran()
    {
        using var factory = CreateFactory(timeoutSeconds: 1);
        using var socket = await ConnectHomeAsync(factory);

        await SendAsync(socket, new { type = "message", message = "Start a long delegation" });

        var error = await WaitForAsync(socket, m => Str(m, "type") == "error");
        error.Should().NotBeNull();
        Str(error!.Value, "errorType").Should().Be("timeout");
        Str(error.Value.GetProperty("receipt"), "summary").Should().Be("Nothing was changed.",
            "a timed-out turn reports what its tools did (TASK-250)");
    }

    [Theory]
    [InlineData(true)]  // the page is closed before the turn ends
    [InlineData(false)] // the page stays, and the turn ends without Dragon's reply
    public async Task A_specification_written_in_a_turn_without_a_reply_becomes_a_project(bool pageClosed)
    {
        // TASK-374: only a delivered reply registered it, and the name then read as taken with no project to show for it
        using var factory = CreateFactory();
        using var socket = await ConnectHomeAsync(factory);
        await SendAsync(socket, new { type = "message", message = "Make me a shop" });
        var status = await WaitForAsync(socket, m => Str(m, "type") == "dragon_status");
        var session = factory.Services.GetRequiredService<DragonService>().GetSession(Str(status!.Value, "sessionId")!)!;

        // Sage's tool, as the turn's delegation runs it
        var written = await session.Sage!.Tools.Single(t => t.Name == "manage_specification").ExecuteAsync("", new Dictionary<string, object>
        {
            ["action"] = "create", ["name"] = "Shop", ["content"] = "# Shop for tea", ["lifecycle_layer"] = false
        });
        File.Exists(Path.Combine(_projectsPath, "shop", "specification.md")).Should().BeTrue(written);
        if (pageClosed)
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);

        // Ended here rather than by a time limit, which under load came before the file was written
        (await factory.Services.GetRequiredService<DragonService>().RequestQueue.StopSessionReplyAsync(session.SessionId)).Should().BeTrue();

        var projects = factory.Services.GetRequiredService<ProjectService>();
        for (var i = 0; i < 150 && projects.GetAllProjects().Count == 0; i++)
            await Task.Delay(100);
        projects.GetAllProjects().Should().ContainSingle().Which.OwnerId.Should().Be(User);
        if (!pageClosed)
            Str((await WaitForAsync(socket, m => Str(m, "type") == "specification_created"))!.Value, "projectId")
                .Should().Be(projects.GetAllProjects().Single().Id);
    }

    [Fact]
    public async Task Stop_ends_the_running_reply_and_the_conversation_keeps_the_message_and_the_note()
    {
        using var factory = CreateFactory();
        var token = factory.Services.GetRequiredService<ITokenProvider>().GenerateToken(new Dictionary<string, string>
        {
            ["sub"] = User, ["scope"] = "view_own,manage_projects,execute_agents"
        }).Token;
        var uri = new UriBuilder(factory.Server.BaseAddress) { Scheme = "ws", Path = "/dragon", Query = $"token={token}" }.Uri;
        using var socket = await factory.Server.CreateWebSocketClient().ConnectAsync(uri, CancellationToken.None);

        // A saved home conversation, so selecting home replays it rather than asking the model for a welcome
        await factory.Services.GetRequiredService<SqlHistoryRepository>().SaveHomeHistoryAsync(User, new List<SessionMessage>
        {
            new(Guid.NewGuid().ToString(), "user_message", new Dictionary<string, object> { ["role"] = "user", ["content"] = "Hello" }, DateTime.UtcNow.AddMinutes(-2)),
            new(Guid.NewGuid().ToString(), "dragon_message", new Dictionary<string, object> { ["type"] = "dragon_message", ["message"] = "Hi" }, DateTime.UtcNow.AddMinutes(-1)),
        });
        await SendAsync(socket, new { type = "select_home" });
        (await WaitForAsync(socket, m => Str(m, "type") == "home_selected")).Should().NotBeNull();

        await SendAsync(socket, new { type = "message", message = "Start a long delegation" });
        (await WaitForAsync(socket, m => Str(m, "type") == "dragon_status")).Should().NotBeNull("the reply is running");
        await Task.Delay(300); // the model call is under way, waiting on a server that never answers

        await SendAsync(socket, new { type = "stop_reply" });

        var stopped = await WaitForAsync(socket, m => Str(m, "type") == "dragon_message");
        stopped.Should().NotBeNull("the stopped turn is answered at once");
        Str(stopped!.Value, "message").Should().Be(DragonRequestQueue.StoppedNote);
        stopped.Value.GetProperty("stopped").GetBoolean().Should().BeTrue();
        Str(stopped.Value.GetProperty("receipt"), "summary").Should().Be("Nothing was changed.");

        var saved = await factory.Services.GetRequiredService<SqlHistoryRepository>().LoadHomeHistoryJsonAsync(User);
        saved.Should().Contain("Start a long delegation").And.Contain(DragonRequestQueue.StoppedNote);
    }
}
