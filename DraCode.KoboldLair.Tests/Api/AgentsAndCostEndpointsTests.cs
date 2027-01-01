using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Birko.Security;
using DraCode.KoboldLair.Data.Entities;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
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
/// <c>GET /api/v1/agents/active</c> and <c>GET /api/v1/cost-report</c> (TASK-046). Agents: the projects with something
/// running, each with its Drakes and Kobolds, the same data as Warden's <c>agent_status</c>; the caller's own projects,
/// every project for an admin asking <c>?scope=all</c>. Cost: the usage of today (<c>daily</c>, the default) or this
/// calendar month (<c>monthly</c>), UTC; the caller's own projects' usage by provider, and for an admin every record, by
/// project too, and the budget status.
/// </summary>
public class AgentsAndCostEndpointsTests : IDisposable
{
    private const string Secret = "test-secret-key-at-least-32-characters-long-xyz";
    private const string Owner = "github:4242";
    private const string OtherOwner = "service:ci";
    private const string Admin = "admin-1";
    private const string OwnerScopes = "view_own,manage_projects,execute_agents";
    private const string AdminScopes = "view_own,view_all,manage_projects,execute_agents";

    private readonly string _projectsPath = Path.Combine(Path.GetTempPath(), "kl-agents-cost-tests", Guid.NewGuid().ToString("N"));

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
            ["KoboldLair:CostTracking:Budget:DailyBudgetUsd"] = "10",
        };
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

    private static HttpRequestMessage Authed(HttpMethod method, string uri, string token) =>
        new(method, uri) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } };

    private static async Task<string> CreateProject(HttpClient client, string token, string name)
    {
        var request = Authed(HttpMethod.Post, "/api/v1/projects", token);
        request.Content = JsonContent.Create(new { name });
        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> GetJson(HttpClient client, string token, string uri)
    {
        var response = await client.SendAsync(Authed(HttpMethod.Get, uri, token));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static void StartKobold(WebApplicationFactory<Program> factory, string projectId, string task) =>
        factory.Services.GetRequiredService<KoboldFactory>().CreateKobold("ollama", "coding", projectId: projectId)
            .AssignTask(Guid.NewGuid(), task, projectId);

    private static Task AddUsage(WebApplicationFactory<Program> factory, string projectId, string provider, double cost, DateTime at, int tokens = 100) =>
        factory.Services.GetRequiredService<Birko.AI.Resilience.Stores.IUsageRepository>().RecordUsageAsync(new Birko.AI.Resilience.Stores.UsageRecordEntity
        {
            ProjectId = projectId, Provider = provider, Model = "m", PromptTokens = 50, CompletionTokens = 50,
            TotalTokens = tokens, EstimatedCostUsd = cost, RecordedAt = at
        });

    private static IEnumerable<string> ProjectIds(JsonElement agents) =>
        agents.EnumerateArray().Select(p => p.GetProperty("projectId").GetString()!);

    [Fact]
    public async Task Active_agents_are_the_callers_projects_with_something_running()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var owner = Token(factory, Owner);
        var other = Token(factory, OtherOwner);
        var mine = await CreateProject(client, owner, "menu");
        var idle = await CreateProject(client, owner, "idle");
        var theirs = await CreateProject(client, other, "billing");
        StartKobold(factory, mine, "Write the menu");
        StartKobold(factory, theirs, "Write the invoices");

        var agents = await GetJson(client, owner, "/api/v1/agents/active");

        ProjectIds(agents).Should().Equal(mine);
        ProjectIds(agents).Should().NotContain(idle, "a project with nothing running is not listed");
        var project = agents[0];
        project.GetProperty("projectName").GetString().Should().Be("menu");
        project.GetProperty("activeKobolds").GetInt32().Should().Be(1);
        project.GetProperty("assignedKobolds").GetInt32().Should().Be(1);
        project.GetProperty("activeDrakes").GetInt32().Should().Be(0);
        var kobold = project.GetProperty("kobolds")[0];
        kobold.GetProperty("agentType").GetString().Should().Be("coding");
        kobold.GetProperty("status").GetString().Should().Be("Assigned");
        kobold.GetProperty("taskDescription").GetString().Should().Be("Write the menu");

        ProjectIds(await GetJson(client, other, "/api/v1/agents/active")).Should().Equal(theirs);
        ProjectIds(await GetJson(client, other, "/api/v1/agents/active?scope=all")).Should().Equal(new[] { theirs },
            "scope=all widens only an admin's view");
    }

    [Fact]
    public async Task An_admin_sees_every_projects_agents_with_scope_all()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var mine = await CreateProject(client, Token(factory, Owner), "menu");
        var theirs = await CreateProject(client, Token(factory, OtherOwner), "billing");
        StartKobold(factory, mine, "Write the menu");
        StartKobold(factory, theirs, "Write the invoices");
        var admin = Token(factory, Admin, AdminScopes);

        ProjectIds(await GetJson(client, admin, "/api/v1/agents/active?scope=all")).Should().BeEquivalentTo(new[] { mine, theirs });
        ProjectIds(await GetJson(client, admin, "/api/v1/agents/active")).Should().BeEmpty("without scope=all an admin sees their own");
    }

    [Fact]
    public async Task The_cost_report_shows_the_callers_own_usage_in_the_period_by_provider()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var owner = Token(factory, Owner);
        var mine = await CreateProject(client, owner, "menu");
        var theirs = await CreateProject(client, Token(factory, OtherOwner), "billing");
        var now = DateTime.UtcNow;
        var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        await AddUsage(factory, mine, "lan2", 1.0, now);
        await AddUsage(factory, mine, "openai", 0.5, now);
        await AddUsage(factory, theirs, "lan2", 2.0, now);
        await AddUsage(factory, mine, "lan2", 4.0, monthStart.AddDays(-1)); // last month: outside both periods

        var daily = await GetJson(client, owner, "/api/v1/cost-report");

        daily.GetProperty("period").GetString().Should().Be("daily", "daily is the default");
        daily.GetProperty("from").GetDateTime().Should().Be(now.Date);
        daily.GetProperty("totals").GetProperty("costUsd").GetDouble().Should().BeApproximately(1.5, 1e-9);
        daily.GetProperty("totals").GetProperty("requests").GetInt32().Should().Be(2);
        daily.GetProperty("totals").GetProperty("tokens").GetInt32().Should().Be(200);
        daily.GetProperty("byProvider").EnumerateArray()
            .Select(p => (p.GetProperty("provider").GetString(), p.GetProperty("costUsd").GetDouble()))
            .Should().Equal(("lan2", 1.0), ("openai", 0.5));
        daily.TryGetProperty("byProject", out _).Should().BeFalse("only an admin sees usage by project");
        daily.TryGetProperty("budget", out _).Should().BeFalse("only an admin sees the global budget");

        var monthly = await GetJson(client, owner, "/api/v1/cost-report?period=monthly");
        monthly.GetProperty("from").GetDateTime().Should().Be(monthStart);
        monthly.GetProperty("totals").GetProperty("costUsd").GetDouble().Should().BeApproximately(1.5, 1e-9,
            "last month's usage is outside this month");
    }

    [Fact]
    public async Task An_admin_gets_every_record_by_provider_and_project_and_the_budget()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var mine = await CreateProject(client, Token(factory, Owner), "menu");
        var theirs = await CreateProject(client, Token(factory, OtherOwner), "billing");
        var now = DateTime.UtcNow;
        await AddUsage(factory, mine, "lan2", 1.0, now);
        await AddUsage(factory, theirs, "lan2", 2.0, now);

        var report = await GetJson(client, Token(factory, Admin, AdminScopes), "/api/v1/cost-report?period=daily");

        report.GetProperty("totals").GetProperty("costUsd").GetDouble().Should().BeApproximately(3.0, 1e-9);
        report.GetProperty("byProject").EnumerateArray()
            .Select(p => (p.GetProperty("projectId").GetString(), p.GetProperty("projectName").GetString(), p.GetProperty("costUsd").GetDouble()))
            .Should().Equal((theirs, "billing", 2.0), (mine, "menu", 1.0));
        // The same budgets and spend as GET /api/v1/budgets
        var budget = report.GetProperty("budget");
        budget.GetProperty("dailyBudgetUsd").GetDouble().Should().Be(10);
        budget.GetProperty("spend").GetProperty("todayUsd").GetDouble().Should().BeApproximately(3.0, 1e-9);
    }

    /// <summary>TASK-399: 2.1 billion tokens in a period used to fail the report with an overflow.</summary>
    [Fact]
    public async Task Token_totals_past_an_ints_range_are_added_up()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var mine = await CreateProject(client, Token(factory, Owner), "menu");
        var second = await CreateProject(client, Token(factory, Owner), "blog");
        foreach (var (project, provider) in new[] { (mine, "lan2"), (second, "lan2"), (mine, "openai") })
            await AddUsage(factory, project, provider, 1.0, DateTime.UtcNow, 1_500_000_000);

        var report = await GetJson(client, Token(factory, Owner), "/api/v1/cost-report?period=monthly");

        report.GetProperty("totals").GetProperty("tokens").GetInt64().Should().Be(4_500_000_000);
        report.GetProperty("byProvider")[0].GetProperty("tokens").GetInt64().Should().Be(3_000_000_000);

        // One more on the same provider and project: a single row past the range, and the budgets' own totals (TASK-413)
        await AddUsage(factory, mine, "lan2", 1.0, DateTime.UtcNow, 1_500_000_000);
        var admin = Token(factory, Admin, AdminScopes + ",manage_config");
        var all = await GetJson(client, admin, "/api/v1/cost-report?period=monthly");
        all.GetProperty("byProject")[0].GetProperty("tokens").GetInt64().Should().Be(4_500_000_000);
        all.GetProperty("budget").GetProperty("spend").GetProperty("todayUsd").GetDouble().Should().BeApproximately(4, 1e-9);
        (await GetJson(client, admin, "/api/v1/budgets")).GetProperty("spend").GetProperty("thisMonthUsd").GetDouble().Should().BeApproximately(4, 1e-9);
    }

    [Fact]
    public async Task An_unknown_period_is_refused()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var response = await client.SendAsync(Authed(HttpMethod.Get, "/api/v1/cost-report?period=weekly", Token(factory, Owner)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/api/v1/agents/active")]
    [InlineData("/api/v1/cost-report")]
    public async Task Both_need_a_signed_in_caller(string uri)
    {
        using var factory = CreateFactory();

        var response = await factory.CreateClient().GetAsync(uri);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
