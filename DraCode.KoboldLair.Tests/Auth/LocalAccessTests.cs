using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DraCode.KoboldLair.Tests.Auth;

/// <summary>
/// A server with sign-in off serves <c>/api/v1</c> to the person at its own machine (TASK-380), and to nobody else: not
/// another machine, not a proxy's caller, not a page of another site.
/// </summary>
public class LocalAccessTests
{
    private static WebApplicationFactory<Program> Factory(params (string Key, string Value)[] settings)
    {
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "false",
            ["Authentication:Jwt:Secret"] = "test-secret-key-at-least-32-characters-long-xyz",
            ["KoboldLair:ProjectsPath"] = Path.Combine(Path.GetTempPath(), "kl-local-access-tests", Guid.NewGuid().ToString("N")),
        };
        foreach (var (key, value) in settings) config[key] = value;
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
    }

    private static Task<HttpContext> AskAsync(WebApplicationFactory<Program> factory, string path, string? from = "127.0.0.1",
        string host = "localhost:57087", string? origin = null, Action<HttpRequest>? also = null) =>
        factory.Server.SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Scheme = "http";
            context.Request.Host = new HostString(host);
            context.Request.Path = path;
            if (origin != null) context.Request.Headers.Origin = origin;
            context.Connection.RemoteIpAddress = from == null ? null : IPAddress.Parse(from);
            also?.Invoke(context.Request);
        });

    private static async Task<JsonElement> BodyAsync(HttpContext context) =>
        (await JsonDocument.ParseAsync(context.Response.Body)).RootElement;

    [Fact]
    public async Task The_person_at_the_machine_sees_the_projects_the_local_Dragon_made()
    {
        using var factory = Factory();
        var folder = Path.Combine(factory.Services.GetRequiredService<IConfiguration>()["KoboldLair:ProjectsPath"]!, "shop");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "specification.md"), "# Shop");
        factory.Services.GetRequiredService<ProjectService>()
            .RegisterProject("shop", Path.Combine(folder, "specification.md"), DragonService.LoopbackOwnerSub);

        var projects = await AskAsync(factory, "/api/v1/projects");

        projects.Response.StatusCode.Should().Be(200);
        (await BodyAsync(projects)).EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().Equal("shop");
        var me = await BodyAsync(await AskAsync(factory, "/api/v1/whoami"));
        me.GetProperty("userId").GetString().Should().Be(DragonService.LoopbackOwnerSub);
    }

    [Theory]
    [InlineData("127.0.0.1", "localhost:57087", 200)]
    [InlineData("::1", "[::1]:57087", 200)]
    [InlineData("::ffff:127.0.0.1", "127.0.0.1:57087", 200)]
    [InlineData("192.168.1.9", "localhost:57087", 401)] // another machine
    [InlineData(null, "localhost:57087", 401)]
    [InlineData("127.0.0.1", "site.example.com:57087", 401)] // a site whose name points here
    public async Task Only_a_request_made_on_the_machine_is_served(string? from, string host, int status)
    {
        using var factory = Factory();

        (await AskAsync(factory, "/api/v1/projects", from, host)).Response.StatusCode.Should().Be(status);
    }

    [Theory]
    [InlineData("X-Forwarded-For", "203.0.113.7")]
    [InlineData("Forwarded", "for=203.0.113.7")]
    public async Task A_request_a_proxy_passed_on_is_not_the_persons(string header, string value)
    {
        using var factory = Factory();

        (await AskAsync(factory, "/api/v1/projects", also: r => r.Headers[header] = value)).Response.StatusCode.Should().Be(401);
    }

    [Theory]
    [InlineData("", "http://localhost:57088", true)]
    [InlineData("", "https://site.example.com", false)]
    [InlineData("", "null", false)]
    [InlineData("https://kl.example.com", "https://kl.example.com", true)]
    [InlineData("https://kl.example.com", "http://localhost:57088", false)]
    [InlineData("https://kl.example.com", "http://localhost:57087", true)] // the server's own API page
    public async Task A_page_of_another_site_gets_nothing(string clientOrigins, string origin, bool served)
    {
        using var factory = Factory(("KoboldLair:Network:ClientOrigins", clientOrigins));

        var response = (await AskAsync(factory, "/api/v1/projects", origin: origin)).Response;

        response.StatusCode.Should().Be(served ? 200 : 403);
        if (!served) response.Headers.AccessControlAllowOrigin.Should().BeEmpty();
    }

    [Fact]
    public async Task A_page_of_another_site_opens_no_socket()
    {
        var factory = Factory();
        try
        {
            var uri = new UriBuilder(factory.Server.BaseAddress) { Scheme = "ws", Path = "/wyvern" }.Uri;
            var foreign = factory.Server.CreateWebSocketClient();
            foreign.ConfigureRequest = r => r.Headers.Origin = "https://site.example.com";
            await FluentActions.Awaiting(() => foreign.ConnectAsync(uri, CancellationToken.None))
                .Should().ThrowAsync<InvalidOperationException>().WithMessage("*403*");

            var own = factory.Server.CreateWebSocketClient();
            own.ConfigureRequest = r => r.Headers.Origin = "http://localhost:57088";
            var socket = await own.ConnectAsync(uri, CancellationToken.None);
            socket.State.Should().Be(WebSocketState.Open);
            socket.Abort();
        }
        finally
        {
            try { factory.Dispose(); }
            catch (Exception ex) when (ex is AggregateException or OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task A_token_lets_nobody_in()
    {
        // With no secret set the server checks tokens with the public development one, which anybody can sign with
        using var factory = Factory(("Authentication:Jwt:Secret", ""));
        var token = factory.Services.GetRequiredService<Birko.Security.ITokenProvider>()
            .GenerateToken(new Dictionary<string, string> { ["sub"] = Guid.NewGuid().ToString(), ["scope"] = "*" }).Token;
        void Carry(HttpRequest request) => request.Headers.Authorization = "Bearer " + token;

        (await AskAsync(factory, "/api/v1/whoami", from: "192.168.1.9", also: Carry)).Response.StatusCode.Should().Be(401);
        (await BodyAsync(await AskAsync(factory, "/api/v1/whoami", also: Carry))).GetProperty("userId").GetString()
            .Should().Be(DragonService.LoopbackOwnerSub, "at the machine the caller is the local user, whatever they carry");
    }

    [Fact]
    public async Task With_sign_in_on_the_machine_makes_no_difference()
    {
        using var factory = Factory(("Authentication:Jwt:Enabled", "true"));

        (await AskAsync(factory, "/api/v1/projects")).Response.StatusCode.Should().Be(401);
    }
}
