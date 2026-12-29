using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Birko.Security;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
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
/// The decision gate over REST (TASK-023): GET shows a project's overrides, the server default
/// (<c>KoboldLair:DecisionGate</c>) and the policy in force; PATCH leaves an absent knob as it is, clears one sent as
/// null (it inherits again) and sets one with a value; only the owner (or an admin) sees or changes it; and the server's
/// Drakes decide by it.
/// </summary>
public class DecisionGateEndpointsTests : IDisposable
{
    private const string Secret = "test-secret-key-at-least-32-characters-long-xyz";
    private const string UserA = "11111111-1111-1111-1111-111111111111";
    private const string UserB = "22222222-2222-2222-2222-222222222222";
    private const string OwnerScopes = "view_own,manage_projects,execute_agents";
    private readonly string _projectsPath = Path.Combine(Path.GetTempPath(), "kl-gate-tests", Guid.NewGuid().ToString("N"));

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
            // The server default: escalations on High tasks and above go to a person, questions wait an hour
            ["KoboldLair:DecisionGate:PersonDecidesFromPriority"] = "High",
            ["KoboldLair:DecisionGate:DecisionTimeoutMinutes"] = "60",
        }));
        builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
    });

    private static string Token(WebApplicationFactory<Program> factory, string sub) =>
        factory.Services.GetRequiredService<ITokenProvider>().GenerateToken(new Dictionary<string, string>
        {
            ["sub"] = sub, ["scope"] = OwnerScopes
        }).Token;

    private static HttpRequestMessage Authed(HttpMethod method, string uri, string token, string? json = null)
    {
        var req = new HttpRequestMessage(method, uri) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } };
        if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return req;
    }

    private static async Task<string> CreateProject(HttpClient client, string token)
    {
        var req = Authed(HttpMethod.Post, "/api/v1/projects", token, JsonSerializer.Serialize(new { name = "Gate" }));
        var resp = await client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage resp)
    {
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public async Task Get_shows_the_overrides_the_server_default_and_the_policy_in_force()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = Token(factory, UserA);
        var id = await CreateProject(client, token);

        var gate = await Json(await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/decision-gate", token)));

        gate.GetProperty("overrides").GetProperty("personDecidesFromPriority").ValueKind.Should().Be(JsonValueKind.Null);
        gate.GetProperty("serverDefault").GetProperty("personDecidesFromPriority").GetString().Should().Be("High");
        gate.GetProperty("effective").GetProperty("personDecidesFromPriority").GetString().Should().Be("High");
        gate.GetProperty("effective").GetProperty("decisionTimeoutMinutes").GetInt32().Should().Be(60);
    }

    [Fact]
    public async Task Patch_sets_a_knob_keeps_an_absent_one_and_clears_one_sent_as_null()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = Token(factory, UserA);
        var id = await CreateProject(client, token);

        var set = await Json(await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/decision-gate", token,
            """{ "personDecidesFromPriority": "Off", "maxQuestionsPerTask": 3, "allowAskHuman": false }""")));
        set.GetProperty("effective").GetProperty("personDecidesFromPriority").GetString().Should().Be("Off", "the project turned the server's knob off");
        set.GetProperty("effective").GetProperty("maxQuestionsPerTask").GetInt32().Should().Be(3);

        var cleared = await Json(await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/decision-gate", token,
            """{ "personDecidesFromPriority": null }""")));
        cleared.GetProperty("overrides").GetProperty("personDecidesFromPriority").ValueKind.Should().Be(JsonValueKind.Null);
        cleared.GetProperty("effective").GetProperty("personDecidesFromPriority").GetString().Should().Be("High", "it inherits again");
        cleared.GetProperty("overrides").GetProperty("maxQuestionsPerTask").GetInt32().Should().Be(3, "an absent knob is left as it is");
        cleared.GetProperty("overrides").GetProperty("allowAskHuman").GetBoolean().Should().BeFalse();

        // Stored: the server's Drakes decide by it
        var gate = factory.Services.GetRequiredService<DrakeFactory>().AskHumanPolicy!;
        gate.For(id).Should().Be(new AskHumanLimits(Allow: false, MaxQuestionsPerTask: 3, Timeout: TimeSpan.FromMinutes(60)));
    }

    [Fact]
    public async Task Every_knob_survives_a_patch_of_another()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = Token(factory, UserA);
        var id = await CreateProject(client, token);
        var url = $"/api/v1/projects/{id}/decision-gate";
        var first = new Dictionary<string, string>
        {
            ["personDecidesFromPriority"] = "\"Low\"", ["personDecidesBelowConfidence"] = "40", ["allowAskHuman"] = "true",
            ["maxQuestionsPerTask"] = "3", ["decisionTimeoutMinutes"] = "15", ["planRevisionApproval"] = "true",
            ["taskRefinementApproval"] = "true",
        };
        var second = new Dictionary<string, string>
        {
            ["personDecidesFromPriority"] = "\"Critical\"", ["personDecidesBelowConfidence"] = "10", ["allowAskHuman"] = "false",
            ["maxQuestionsPerTask"] = "5", ["decisionTimeoutMinutes"] = "0", ["planRevisionApproval"] = "false",
            ["taskRefinementApproval"] = "false",
        };
        static string Body(IEnumerable<KeyValuePair<string, string>> knobs) =>
            "{" + string.Join(",", knobs.Select(k => $"\"{k.Key}\":{k.Value}")) + "}";
        async Task<Dictionary<string, string>> Patch(string body) =>
            (await Json(await client.SendAsync(Authed(HttpMethod.Patch, url, token, body)))).GetProperty("overrides")
                .EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetRawText());

        var expected = await Patch(Body(first));
        expected.Should().BeEquivalentTo(first, "every knob the gate has is set here; add a new one to both lists");

        foreach (var knob in second)
        {
            expected[knob.Key] = knob.Value;
            (await Patch(Body([knob]))).Should().BeEquivalentTo(expected, $"only {knob.Key} was sent");
        }
        (await Patch("{}")).Should().BeEquivalentTo(second);
    }

    [Fact]
    public async Task Patch_sets_the_approval_knobs_and_the_servers_Drakes_read_them()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = Token(factory, UserA);
        var id = await CreateProject(client, token);

        var set = await Json(await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/decision-gate", token,
            """{ "planRevisionApproval": true, "taskRefinementApproval": false }""")));

        set.GetProperty("effective").GetProperty("planRevisionApproval").GetBoolean().Should().BeTrue();
        set.GetProperty("overrides").GetProperty("taskRefinementApproval").GetBoolean().Should().BeFalse();
        factory.Services.GetRequiredService<DrakeFactory>().ProposalPolicy!.ApprovalFor(id)
            .Should().Be(new ProposalApproval(PlanRevisions: true, TaskRefinements: false, Timeout: TimeSpan.FromMinutes(60)));
    }

    [Theory]
    [InlineData("""{ "planRevisionApproval": "yes" }""")]
    [InlineData("""{ "personDecidesFromPriority": "Urgent" }""")]
    [InlineData("""{ "personDecidesBelowConfidence": 101 }""")]
    [InlineData("""{ "maxQuestionsPerTask": -1 }""")]
    [InlineData("""{ "decisionTimeoutMinutes": -5 }""")]
    [InlineData("""{ "unknownKnob": 1 }""")]
    [InlineData("""[]""")]
    public async Task An_invalid_patch_is_a_400_and_changes_nothing(string body)
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = Token(factory, UserA);
        var id = await CreateProject(client, token);

        var resp = await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/decision-gate", token, body));

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        factory.Services.GetRequiredService<ProjectService>().GetProject(id)!.DecisionGate.Should().BeNull();
    }

    [Fact]
    public async Task Another_users_project_reads_as_not_found()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var id = await CreateProject(client, Token(factory, UserA));
        var other = Token(factory, UserB);

        (await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/decision-gate", other))).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/decision-gate", other, """{ "allowAskHuman": false }""")))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        factory.Services.GetRequiredService<ProjectService>().GetProject(id)!.DecisionGate.Should().BeNull();
    }
}
