using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Birko.Security;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Server.Models.WebSocket;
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

namespace DraCode.KoboldLair.Tests.Api;

/// <summary>
/// Who may start a run on a project, the same over <c>POST /api/v1/runs</c> and <c>/kobold</c> (TASK-346): it takes
/// <c>execute_agents</c>, and another owner's project is answered like one that is not there. The project here has no
/// tasks, so a caller let through is told its task is missing and no Kobold starts.
/// </summary>
public class RunAccessTests : IDisposable
{
    private const string Owner = "github:1";
    private const string Stranger = "github:2";
    private const string User = "view_own,manage_projects,execute_agents";
    private const string Admin = User + ",view_all,manage_users,manage_config";
    private const string ProjectName = "secret-shop";
    private const string LetThrough = "task 'T-1' not found";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kl-run-access-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private async Task<(WebApplicationFactory<Program> Factory, string ProjectId)> StartAsync(bool signIn = true)
    {
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = signIn ? "true" : "false",
            ["Authentication:Jwt:Secret"] = "test-secret-key-at-least-32-characters-long-xyz",
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["KoboldLair:ProjectsPath"] = _root,
        };
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
        var project = new Project { Name = ProjectName, OwnerId = Owner, ExecutionState = ProjectExecutionState.Running };
        await factory.Services.GetRequiredService<IProjectRepository>().AddAsync(project);
        return (factory, project.Id);
    }

    private static string Token(WebApplicationFactory<Program> factory, string sub, string scope) =>
        factory.Services.GetRequiredService<ITokenProvider>().GenerateToken(
            new Dictionary<string, string> { ["sub"] = sub, ["scope"] = scope }).Token;

    private static object Run(string projectId) => new { mode = "project", projectId, taskId = "T-1" };

    private static async Task<(HttpStatusCode Status, string Body)> Rest(WebApplicationFactory<Program> factory, string token, string projectId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/runs") { Content = JsonContent.Create(Run(projectId)) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await factory.CreateClient().SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>The first frame <c>/kobold</c> answers, as type and message.</summary>
    private static async Task<(string Type, string Message)> Socket(WebApplicationFactory<Program> factory, string? token, string projectId)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var uri = new UriBuilder(factory.Server.BaseAddress) { Scheme = "ws", Path = "/kobold", Query = token == null ? "" : $"token={Uri.EscapeDataString(token)}" }.Uri;
        using var socket = await factory.Server.CreateWebSocketClient().ConnectAsync(uri, limit.Token);
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(Run(projectId)), WebSocketMessageType.Text, true, limit.Token);
        var buffer = new byte[16 * 1024];
        var received = await socket.ReceiveAsync(buffer, limit.Token);
        using var frame = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, received.Count));
        return (frame.RootElement.GetProperty("type").GetString()!, frame.RootElement.GetProperty("message").GetString()!);
    }

    [Fact]
    public async Task Another_owners_project_is_answered_like_one_that_is_not_there_and_leaves_no_run()
    {
        var (factory, id) = await StartAsync();
        using var _ = factory;
        var token = Token(factory, Stranger, User);

        var (status, body) = await Rest(factory, token, id);
        var (unknownStatus, unknownBody) = await Rest(factory, token, "no-such-id");
        var frame = await Socket(factory, token, id);
        var unknownFrame = await Socket(factory, token, "no-such-id");

        status.Should().Be(HttpStatusCode.NotFound);
        unknownStatus.Should().Be(status);
        body.Should().NotContain(ProjectName);
        body.Replace(id, "ID").Should().Be(unknownBody.Replace("no-such-id", "ID"));
        frame.Type.Should().Be("error");
        frame.Message.Should().NotContain(ProjectName);
        frame.Message.Replace(id, "ID").Should().Be(unknownFrame.Message.Replace("no-such-id", "ID"));
        factory.Services.GetRequiredService<RunRegistry>().List().Should().BeEmpty("a refused start is no run");
    }

    [Theory]
    [InlineData(Owner, User)]
    [InlineData("github:9", Admin)]
    public async Task The_owner_and_an_admin_get_past_the_check(string sub, string scope)
    {
        var (factory, id) = await StartAsync();
        using var _ = factory;
        var token = Token(factory, sub, scope);

        var (status, body) = await Rest(factory, token, id);

        status.Should().Be(HttpStatusCode.BadRequest);
        JsonDocument.Parse(body).RootElement.GetProperty("error").GetString().Should().StartWith(LetThrough);
        (await Socket(factory, token, id)).Message.Should().StartWith(LetThrough);
    }

    [Theory]
    [InlineData(Owner, "view_own")]
    [InlineData("github:9", "view_all")] // the viewer role: it sees every project and starts nothing
    [InlineData("github:9", "view_own,view_all")]
    public async Task Without_execute_agents_nothing_starts(string sub, string scope)
    {
        var (factory, id) = await StartAsync();
        using var _ = factory;
        var token = Token(factory, sub, scope);

        (await Rest(factory, token, id)).Status.Should().Be(HttpStatusCode.Forbidden);
        var frame = await Socket(factory, token, id);

        frame.Type.Should().Be("error");
        frame.Message.Should().Contain("execute_agents").And.NotContain(ProjectName);
        factory.Services.GetRequiredService<RunRegistry>().List().Should().BeEmpty();
    }

    [Fact]
    public async Task With_sign_in_off_the_local_user_starts_runs_on_any_project()
    {
        var (factory, id) = await StartAsync(signIn: false);
        using var _ = factory;

        (await Socket(factory, null, id)).Message.Should().StartWith(LetThrough);
    }

    [Fact]
    public async Task The_handler_itself_refuses_another_owners_project()
    {
        var (factory, id) = await StartAsync();
        using var _ = factory;
        var handler = factory.Services.GetServices<IKoboldRunModeHandler>().Single(h => h.Mode == "project");

        var start = () => handler.StartAsync(new KoboldRunRequest { Mode = "project", ProjectId = id, TaskId = "T-1" }, Guid.NewGuid(),
            new KoboldCaller(Stranger, false, null, null), CancellationToken.None);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be($"project '{id}' not found");
    }
}
