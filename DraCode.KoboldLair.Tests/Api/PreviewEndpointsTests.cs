using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Birko.Security;
using DraCode.KoboldLair.Models.Projects;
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

namespace DraCode.KoboldLair.Tests.Api;

/// <summary>
/// <c>/api/v1/projects/{id}/preview</c> (TASK-143): GET the state, POST to publish, DELETE to unpublish, POST …/keep for
/// the reminder; the owner's (or an admin's) only; off (409) until KoboldLair:Previews:Path and Domain are set.
/// </summary>
public class PreviewEndpointsTests : IDisposable
{
    private const string Secret = "test-secret-key-at-least-32-characters-long-xyz";
    private const string Owner = "11111111-1111-1111-1111-111111111111";
    private const string Stranger = "22222222-2222-2222-2222-222222222222";
    private const string OwnerScopes = "view_own,manage_projects,execute_agents";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kl-preview-api", Guid.NewGuid().ToString("N"));
    private string Previews => Path.Combine(_root, "previews");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private WebApplicationFactory<Program> CreateFactory(bool configured = true)
    {
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:Jwt:Secret"] = Secret,
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["KoboldLair:ProjectsPath"] = Path.Combine(_root, "projects"),
        };
        if (configured)
        {
            config["KoboldLair:Previews:Path"] = Previews;
            config["KoboldLair:Previews:Domain"] = "preview.example";
        }
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
    }

    private static string Token(WebApplicationFactory<Program> factory, string sub, string scope = OwnerScopes) =>
        factory.Services.GetRequiredService<ITokenProvider>().GenerateToken(new Dictionary<string, string>
        {
            ["sub"] = sub,
            ["scope"] = scope
        }).Token;

    private static HttpRequestMessage Authed(HttpMethod method, string uri, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } };
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    /// <summary>A project of <paramref name="token"/>'s user whose workspace holds an index.html.</summary>
    private static async Task<string> ProjectWithSiteAsync(WebApplicationFactory<Program> factory, HttpClient client, string token)
    {
        var created = await client.SendAsync(Authed(HttpMethod.Post, "/api/v1/projects", token, new { name = "flappy" }));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("id").GetString()!;
        var workspace = ProjectWorkspace.For(factory.Services.GetRequiredService<ProjectService>().GetProject(id)!);
        Directory.CreateDirectory(Path.Combine(workspace, "dist"));
        File.WriteAllText(Path.Combine(workspace, "dist", "index.html"), "<h1>flap</h1>");
        return id;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [Fact]
    public async Task The_owner_publishes_reads_keeps_and_unpublishes()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = Token(factory, Owner);
        var id = await ProjectWithSiteAsync(factory, client, token);

        var before = await JsonAsync(await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/preview", token)));
        before.GetProperty("configured").GetBoolean().Should().BeTrue();
        before.GetProperty("published").GetBoolean().Should().BeFalse();
        before.GetProperty("suggestedFolder").GetString().Should().Be("dist");

        var publish = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/projects/{id}/preview", token, new { }));
        publish.StatusCode.Should().Be(HttpStatusCode.OK, await publish.Content.ReadAsStringAsync());
        var published = await JsonAsync(publish);
        var url = published.GetProperty("url").GetString()!;
        url.Should().MatchRegex(@"^https://flappy-[a-z0-9]{6}\.preview\.example/$");
        Directory.EnumerateDirectories(Previews).Should().ContainSingle();

        var state = await JsonAsync(await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/preview", token)));
        state.GetProperty("published").GetBoolean().Should().BeTrue();
        state.GetProperty("url").GetString().Should().Be(url);
        state.GetProperty("folder").GetString().Should().Be("dist");
        state.GetProperty("files").GetInt32().Should().Be(1);

        (await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/projects/{id}/preview/keep", token))).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.SendAsync(Authed(HttpMethod.Delete, $"/api/v1/projects/{id}/preview", token))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Directory.EnumerateDirectories(Previews).Should().BeEmpty();
        (await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/projects/{id}/preview/keep", token))).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "nothing is published to keep");
    }

    [Fact]
    public async Task Another_user_cannot_see_or_publish_an_admin_can()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var id = await ProjectWithSiteAsync(factory, client, Token(factory, Owner));
        var stranger = Token(factory, Stranger);

        (await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/preview", stranger))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/projects/{id}/preview", stranger, new { }))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.SendAsync(Authed(HttpMethod.Delete, $"/api/v1/projects/{id}/preview", stranger))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        Directory.Exists(Previews).Should().BeFalse();

        var admin = Token(factory, "33333333-3333-3333-3333-333333333333", "*");
        (await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/projects/{id}/preview", admin, new { }))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_refused_folder_is_422_with_the_reason()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = Token(factory, Owner);
        var id = await ProjectWithSiteAsync(factory, client, token);

        var refused = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/projects/{id}/preview", token, new { folder = "../.." }));

        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await JsonAsync(refused)).GetProperty("error").GetString().Should().Contain("outside");
    }

    [Fact]
    public async Task Without_a_path_and_a_domain_previews_are_off()
    {
        using var factory = CreateFactory(configured: false);
        var client = factory.CreateClient();
        var token = Token(factory, Owner);
        var id = await ProjectWithSiteAsync(factory, client, token);

        var state = await JsonAsync(await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/preview", token)));
        state.GetProperty("configured").GetBoolean().Should().BeFalse();

        (await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/projects/{id}/preview", token, new { }))).StatusCode
            .Should().Be(HttpStatusCode.Conflict);
    }
}
