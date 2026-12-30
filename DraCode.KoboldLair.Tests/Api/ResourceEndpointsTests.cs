using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Birko.Security;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Api;

/// <summary>
/// Coverage for the /api/v1 resource surface (TASK-043): projects, specification, features, tasks and
/// plans. Verifies per-verb behavior, owner-scoping (a caller never sees/reads another's project → 404,
/// admin <c>?scope=all</c> sees all), and that the handlers wrap the real services end-to-end. Runs on the
/// A throwaway temp SQLite database, so each test starts with empty task and plan stores.
/// Mirrors <see cref="RunsEndpointsTests"/>'s WebApplicationFactory harness.
/// </summary>
public class ResourceEndpointsTests : IDisposable
{
    private const string Secret = "test-secret-key-at-least-32-characters-long-xyz";
    private const string UserA = "11111111-1111-1111-1111-111111111111";
    private const string UserB = "22222222-2222-2222-2222-222222222222";
    // Owner actions need manage_projects + execute_agents (retry) alongside view_own. The permission claim
    // is comma-split (Program.cs), so a multi-permission token is comma-joined.
    private const string OwnerScopes = "view_own,manage_projects,execute_agents";

    private readonly string _projectsPath =
        Path.Combine(Path.GetTempPath(), "kl-resource-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_projectsPath)) Directory.Delete(_projectsPath, recursive: true); } catch { }
    }

    private WebApplicationFactory<Program> CreateFactory(Dictionary<string, string?>? extraConfig = null)
    {
        var config = new Dictionary<string, string?>(extraConfig ?? new())
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:Jwt:Secret"] = Secret,
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["KoboldLair:ProjectsPath"] = _projectsPath,
        };

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
    }

    private static string MintToken(WebApplicationFactory<Program> factory, string sub, string scope) =>
        factory.Services.GetRequiredService<ITokenProvider>().GenerateToken(new Dictionary<string, string>
        {
            ["sub"] = sub,
            ["scope"] = scope
        }).Token;

    private static HttpRequestMessage Authed(HttpMethod method, string uri, string token, object? body = null)
    {
        var req = new HttpRequestMessage(method, uri) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } };
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private static async Task<string> CreateProject(HttpClient client, string token, string name, string? spec = null)
    {
        var resp = await client.SendAsync(Authed(HttpMethod.Post, "/api/v1/projects", token,
            new { name, specificationContent = spec }));
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Post_projects_without_token_returns_401()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/api/v1/projects", new { name = "x" });

        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_unreadable_features_file_is_a_409_that_names_it_and_is_not_saved_over()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "menu", "# Menu");
        var sidecar = Path.Combine(_projectsPath, "menu", "specification.features.json");
        File.WriteAllText(sidecar, "{ \"features\": [");

        foreach (var request in new[]
                 {
                     Authed(HttpMethod.Get, $"/api/v1/projects/{id}/specification", token),
                     Authed(HttpMethod.Get, $"/api/v1/projects/{id}/features", token),
                     Authed(HttpMethod.Post, $"/api/v1/projects/{id}/features", token, new { name = "Pay", description = "Pay" }),
                     Authed(HttpMethod.Put, $"/api/v1/projects/{id}/specification", token, new { content = "# Gone" }),
                 })
        {
            var resp = await client.SendAsync(request);
            resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await resp.Content.ReadAsStringAsync()).Should().Contain("specification.features.json").And.NotContain(_projectsPath);
        }

        File.ReadAllText(sidecar).Should().Be("{ \"features\": [");
        File.ReadAllText(Path.Combine(_projectsPath, "menu", "specification.md")).Should().Be("# Menu");
    }

    private static async Task<bool> Lifecycle(HttpClient client, string token, string id)
    {
        var resp = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}", token));
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("lifecycleEnabled").GetBoolean();
    }

    [Fact]
    public async Task The_lifecycle_layer_starts_on_or_as_asked_and_its_owner_switches_it()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var tokenA = MintToken(factory, UserA, OwnerScopes);
        var tokenB = MintToken(factory, UserB, OwnerScopes);

        var on = await CreateProject(client, tokenA, "LayerOn");
        var created = await client.SendAsync(Authed(HttpMethod.Post, "/api/v1/projects", tokenA,
            new { name = "LayerOff", lifecycleEnabled = false }));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        createdDoc.RootElement.GetProperty("lifecycleEnabled").GetBoolean().Should().BeFalse();
        var off = createdDoc.RootElement.GetProperty("id").GetString()!;

        (await Lifecycle(client, tokenA, on)).Should().BeTrue("a new project starts with the layer on (TASK-211)");
        var onFolder = Path.GetDirectoryName(factory.Services.GetRequiredService<IProjectRepository>().GetById(on)!.Paths.Specification)!;
        File.Exists(Path.Combine(onFolder, "AGENTS.md")).Should().BeTrue("a new switched-on project starts with the full layer (TASK-213)");
        var offFolder = Path.GetDirectoryName(factory.Services.GetRequiredService<IProjectRepository>().GetById(off)!.Paths.Specification)!;
        File.Exists(Path.Combine(offFolder, "AGENTS.md")).Should().BeFalse();
        (await Lifecycle(client, tokenA, off)).Should().BeFalse();

        var switched = await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{off}/lifecycle", tokenA, new { enabled = true }));
        switched.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Lifecycle(client, tokenA, off)).Should().BeTrue();

        (await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{off}/lifecycle", tokenB, new { enabled = false })))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "another owner's project");
        (await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{off}/lifecycle", tokenA, new { })))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "enabled or commit is required");
        (await Lifecycle(client, tokenA, off)).Should().BeTrue();

        // Whether KoboldLair commits its lifecycle files (TASK-213): on for a new project, switched apart from the layer
        async Task<bool> Commits(string id)
        {
            using var doc = JsonDocument.Parse(await (await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}", tokenA))).Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("lifecycleCommits").GetBoolean();
        }
        (await Commits(on)).Should().BeTrue();
        (await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{on}/lifecycle", tokenA, new { commit = false })))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await Commits(on)).Should().BeFalse();
        (await Lifecycle(client, tokenA, on)).Should().BeTrue("the layer itself stays on");
    }

    [Fact]
    public async Task Create_then_list_round_trips_for_the_owner()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);

        var id = await CreateProject(client, token, "Alpha");

        var list = await client.SendAsync(Authed(HttpMethod.Get, "/api/v1/projects", token));
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        doc.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetString())
            .Should().Contain(id);
    }

    [Fact]
    public async Task Project_listing_is_owner_scoped_and_admin_sees_all()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var tokenA = MintToken(factory, UserA, OwnerScopes);
        var tokenB = MintToken(factory, UserB, OwnerScopes);
        var admin = MintToken(factory, "33333333-3333-3333-3333-333333333333", "*");

        var idA = await CreateProject(client, tokenA, "OwnedByA");

        // B's list must not contain A's project.
        var bList = await client.SendAsync(Authed(HttpMethod.Get, "/api/v1/projects", tokenB));
        using (var doc = JsonDocument.Parse(await bList.Content.ReadAsStringAsync()))
            doc.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetString())
                .Should().NotContain(idA);

        // B cannot read A's project directly → 404 (not 403).
        var bGet = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{idA}", tokenB));
        bGet.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Admin ?scope=all sees A's project.
        var adminList = await client.SendAsync(Authed(HttpMethod.Get, "/api/v1/projects?scope=all", admin));
        using (var doc = JsonDocument.Parse(await adminList.Content.ReadAsStringAsync()))
            doc.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetString())
                .Should().Contain(idA);
    }

    [Fact]
    public async Task Project_listing_carries_each_projects_task_counts()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var tokenA = MintToken(factory, UserA, OwnerScopes);
        var tokenB = MintToken(factory, UserB, OwnerScopes);
        var admin = MintToken(factory, "33333333-3333-3333-3333-333333333333", "*");

        var idA = await CreateProject(client, tokenA, "Counted");
        var idB = await CreateProject(client, tokenB, "Untouched");
        var taskRepo = factory.Services.GetRequiredService<ITaskRepository>();
        foreach (var status in new[] { TaskStatus.Done, TaskStatus.Done, TaskStatus.Working, TaskStatus.NotInitialized,
                     TaskStatus.Failed, TaskStatus.Unassigned, TaskStatus.AwaitingHumanDecision })
            await taskRepo.AddTaskAsync(idA, "backend", new TaskRecord { Task = $"t-{status}", ProjectId = idA, Status = status });

        static Dictionary<string, JsonElement> Listing(string json) =>
            JsonDocument.Parse(json).RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!, e => e.Clone());

        var aList = Listing(await (await client.SendAsync(Authed(HttpMethod.Get, "/api/v1/projects", tokenA))).Content.ReadAsStringAsync());
        aList.Keys.Should().Equal(idA);
        var counts = aList[idA].GetProperty("tasks");
        counts.GetProperty("total").GetInt32().Should().Be(7);
        counts.GetProperty("done").GetInt32().Should().Be(2);
        counts.GetProperty("inProgress").GetInt32().Should().Be(2, "a task a Kobold has taken (NotInitialized) or is working on");
        counts.GetProperty("failed").GetInt32().Should().Be(1);

        var bList = Listing(await (await client.SendAsync(Authed(HttpMethod.Get, "/api/v1/projects", tokenB))).Content.ReadAsStringAsync());
        bList.Keys.Should().Equal(idB);
        bList[idB].GetProperty("tasks").GetProperty("total").GetInt32().Should().Be(0);

        var all = Listing(await (await client.SendAsync(Authed(HttpMethod.Get, "/api/v1/projects?scope=all", admin))).Content.ReadAsStringAsync());
        all.Keys.Should().Contain(new[] { idA, idB });
        all[idA].GetProperty("tasks").GetProperty("done").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Post_project_with_existing_name_returns_409_and_does_not_overwrite_another_owner()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var tokenA = MintToken(factory, UserA, OwnerScopes);
        var tokenB = MintToken(factory, UserB, OwnerScopes);

        var idA = await CreateProject(client, tokenA, "Shared", spec: "A's content");

        // User B tries to create a project with the same (folder-deriving) name → 409, no overwrite, no leak.
        var collide = await client.SendAsync(Authed(HttpMethod.Post, "/api/v1/projects", tokenB,
            new { name = "Shared", specificationContent = "B's content" }));
        collide.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // A's project + spec are untouched, and B never received A's project id.
        var aSpec = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{idA}/specification", tokenA));
        using var doc = JsonDocument.Parse(await aSpec.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("content").GetString().Should().Be("A's content");
    }

    [Fact]
    public async Task Post_project_with_subjectless_caller_returns_400_not_500()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        // A token without a 'sub' has no caller identity, so it cannot own a project.
        var token = factory.Services.GetRequiredService<ITokenProvider>().GenerateToken(
            new Dictionary<string, string> { ["scope"] = OwnerScopes }).Token;

        var resp = await client.SendAsync(Authed(HttpMethod.Post, "/api/v1/projects", token, new { name = "NoOwner" }));

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a subject-less caller can't own a project — clean 400, no orphaned files");
    }

    // GitHub sign-in and service accounts carry non-GUID subjects (TASK-141)
    [Theory]
    [InlineData("github:4242", "github:4343")]
    [InlineData("service:bot", "service:other")]
    public async Task A_caller_with_a_non_guid_subject_owns_the_projects_it_creates(string owner, string stranger)
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var ownerToken = MintToken(factory, owner, OwnerScopes);
        var strangerToken = MintToken(factory, stranger, OwnerScopes);

        var id = await CreateProject(client, ownerToken, "NonGuidOwned");

        factory.Services.GetRequiredService<IProjectRepository>().GetById(id)!.OwnerId.Should().Be(owner);
        (await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}", ownerToken)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await (await client.SendAsync(
                   Authed(HttpMethod.Get, "/api/v1/projects", ownerToken))).Content.ReadAsStringAsync()))
            doc.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetString()).Should().Contain(id);

        (await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}", strangerToken)))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        using (var doc = JsonDocument.Parse(await (await client.SendAsync(
                   Authed(HttpMethod.Get, "/api/v1/projects", strangerToken))).Content.ReadAsStringAsync()))
            doc.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetString()).Should().NotContain(id);
    }

    [Fact]
    public async Task A_github_caller_can_open_a_project_dragon_registered_for_it()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        // Dragon stores the raw subject as the owner
        var project = factory.Services.GetRequiredService<DraCode.KoboldLair.Services.ProjectService>()
            .RegisterProject("FromDragon", Path.Combine(_projectsPath, "from-dragon", "specification.md"), "github:4242");

        var resp = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{project.Id}",
            MintToken(factory, "github:4242", OwnerScopes)));

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("github:4242")]
    [InlineData("service:bot")]
    [InlineData(UserA)]
    public async Task Whoami_reports_the_raw_subject(string sub)
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var resp = await client.SendAsync(Authed(HttpMethod.Get, "/api/v1/whoami", MintToken(factory, sub, OwnerScopes)));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("userId").GetString().Should().Be(sub);
    }

    [Fact]
    public async Task Delete_project_removes_it()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);

        var id = await CreateProject(client, token, "ToDelete");
        await SetExecution(client, token, id, "Cancelled");
        var del = await client.SendAsync(Authed(HttpMethod.Delete, $"/api/v1/projects/{id}", token));
        del.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var get = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}", token));
        get.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task<HttpResponseMessage> PatchExecution(HttpClient client, string token, string id, string state) =>
        await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/execution", token, new { state }));

    private static async Task SetExecution(HttpClient client, string token, string id, string state)
    {
        var response = await PatchExecution(client, token, id, state);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Deleting_a_project_that_is_not_cancelled_is_refused_and_keeps_it()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "StillRunning");

        var del = await client.SendAsync(Authed(HttpMethod.Delete, $"/api/v1/projects/{id}", token));

        del.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await del.Content.ReadAsStringAsync()).Should().Contain("cancel");
        (await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}", token))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_cancelled_project_is_deleted_with_its_folder()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "Doomed");
        var folder = Path.GetDirectoryName(factory.Services.GetRequiredService<IProjectRepository>().GetById(id)!.Paths.Specification)!;
        Directory.Exists(folder).Should().BeTrue();

        await SetExecution(client, token, id, "Cancelled");
        var del = await client.SendAsync(Authed(HttpMethod.Delete, $"/api/v1/projects/{id}", token));

        del.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Directory.Exists(folder).Should().BeFalse("REST removes the project's folder with it");
    }

    [Fact]
    public async Task Another_callers_project_can_be_neither_cancelled_nor_deleted()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var owner = MintToken(factory, UserA, OwnerScopes);
        var other = MintToken(factory, UserB, OwnerScopes);
        var id = await CreateProject(client, owner, "NotYours");

        (await PatchExecution(client, other, id, "Cancelled")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await SetExecution(client, owner, id, "Cancelled");
        (await client.SendAsync(Authed(HttpMethod.Delete, $"/api/v1/projects/{id}", other))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_execution_state_is_paused_resumed_suspended_and_cancelled_and_cancelled_is_final()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "Lifecycle");

        foreach (var state in new[] { "Paused", "Running", "suspended", "Cancelled" })
        {
            var response = await PatchExecution(client, token, id, state);
            response.StatusCode.Should().Be(HttpStatusCode.OK, state);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("executionState").GetString().Should().BeEquivalentTo(state);
        }

        (await PatchExecution(client, token, id, "Running")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PatchExecution(client, token, id, "Paused")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PatchExecution(client, token, id, "Sleeping")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void The_test_host_does_not_read_the_developers_appsettings_local_json()
    {
        // The file is the developer's own (git-ignored); a test host reading it behaves differently per machine (TASK-104)
        using var factory = CreateFactory();

        var sources = ((IConfigurationRoot)factory.Services.GetRequiredService<IConfiguration>()).Providers
            .OfType<Microsoft.Extensions.Configuration.Json.JsonConfigurationProvider>()
            .Select(p => p.Source.Path);

        sources.Should().NotContain(path => path != null && path.EndsWith("appsettings.local.json", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Delete_project_releases_its_Wyvern()
    {
        // The test's own provider, so a Wyvern can be built without anything from the machine (TASK-093 / TASK-104)
        using var factory = CreateFactory(new()
        {
            ["KoboldLair:DefaultProvider"] = "test-ollama",
            ["KoboldLair:Providers:0:Name"] = "test-ollama",
            ["KoboldLair:Providers:0:Type"] = "ollama",
            ["KoboldLair:Providers:0:DefaultModel"] = "m1",
            ["KoboldLair:Providers:0:IsEnabled"] = "true",
            ["KoboldLair:Providers:0:RequiresApiKey"] = "false",
            ["KoboldLair:Providers:0:CompatibleAgents:0"] = "all",
        });
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "WithWyvern");
        var wyverns = factory.Services.GetRequiredService<WyvernFactory>();
        wyverns.CreateWyvern("WithWyvern", Path.Combine(_projectsPath, "withwyvern", "specification.md"),
            Path.Combine(_projectsPath, "withwyvern"), projectId: id);

        await SetExecution(client, token, id, "Cancelled");
        var del = await client.SendAsync(Authed(HttpMethod.Delete, $"/api/v1/projects/{id}", token));

        del.StatusCode.Should().Be(HttpStatusCode.NoContent);
        wyverns.GetWyvern("WithWyvern").Should().BeNull();
    }

    [Fact]
    public async Task Put_specification_bumps_version_and_get_round_trips()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);

        var id = await CreateProject(client, token, "Spec", spec: "v1");

        var put = await client.SendAsync(Authed(HttpMethod.Put, $"/api/v1/projects/{id}/specification", token,
            new { content = "v2 body" }));
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await put.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("version").GetInt32().Should().BeGreaterThan(1);

        var get = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/specification", token));
        using (var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("content").GetString().Should().Be("v2 body");
    }

    [Fact]
    public async Task Put_specification_on_an_analysed_project_marks_it_modified_as_Dragon_does()
    {
        // TASK-240: a change made through REST was never re-analysed, so its new rules reached neither Wyvern nor Wyrm
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "Spec", spec: "v1");
        var projects = factory.Services.GetRequiredService<DraCode.KoboldLair.Services.ProjectService>();
        projects.UpdateProjectStatus(id, DraCode.KoboldLair.Models.Projects.ProjectStatus.InProgress);

        (await client.SendAsync(Authed(HttpMethod.Put, $"/api/v1/projects/{id}/specification", token, new { content = "v2 body" })))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        projects.GetProject(id)!.Status.Should().Be(DraCode.KoboldLair.Models.Projects.ProjectStatus.SpecificationModified);
    }

    [Fact]
    public async Task Feature_create_list_delete_round_trips()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);

        var id = await CreateProject(client, token, "Feat", spec: "# spec");

        var create = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/projects/{id}/features", token,
            new { name = "Login", description = "auth", priority = "high" }));
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        string featureId;
        using (var doc = JsonDocument.Parse(await create.Content.ReadAsStringAsync()))
            featureId = doc.RootElement.GetProperty("id").GetString()!;

        var list = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/features", token));
        using (var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
            doc.RootElement.EnumerateArray().Should().ContainSingle()
                .Which.GetProperty("name").GetString().Should().Be("Login");

        var del = await client.SendAsync(Authed(HttpMethod.Delete, $"/api/v1/projects/{id}/features/{featureId}", token));
        del.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var after = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/features", token));
        using (var doc = JsonDocument.Parse(await after.Content.ReadAsStringAsync()))
            doc.RootElement.GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Features_added_and_deleted_over_REST_are_in_the_history_and_only_a_draft_can_be_deleted()
    {
        // TASK-386: REST deleted a feature in any status, and left no trace of adding or deleting one
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "Traced", spec: "# spec");
        var specs = factory.Services.GetRequiredService<DraCode.KoboldLair.Services.SpecificationService>();
        var events = factory.Services.GetRequiredService<DraCode.KoboldLair.Services.EventSourcing.SpecificationEventService>();
        (await AddFeature(client, token, id, "Login")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await AddFeature(client, token, id, "Busy")).StatusCode.Should().Be(HttpStatusCode.Created);
        var spec = (await specs.LoadByNameAsync("Traced"))!;
        var (login, busy) = (spec.Features[0], spec.Features[1]);
        Task<HttpResponseMessage> Delete(string feature) =>
            client.SendAsync(Authed(HttpMethod.Delete, $"/api/v1/projects/{id}/features/{feature}", token));

        foreach (var status in new[] { DraCode.KoboldLair.Models.Tasks.FeatureStatus.Ready, DraCode.KoboldLair.Models.Tasks.FeatureStatus.InProgress })
        {
            busy.Status = status;
            await DraCode.KoboldLair.Services.SpecificationService.PersistFeaturesAsync(spec);
            var refused = await Delete(busy.Id);
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("only a Draft feature");
        }
        (await Delete(login.Id)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Delete("no-such-feature")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await FeatureNames(client, token, id)).Should().Equal("Busy");
        var history = (await events.GetSpecificationHistoryAsync(spec.Id)).ToList();
        history.Where(e => e.EventType == "FeatureAdded").Should().HaveCount(2);
        history.Where(e => e.EventType == "FeatureRemoved").Should().ContainSingle()
            .Which.EventData.Should().Contain(login.Id).And.Contain("Login");
    }

    [Fact]
    public async Task A_draft_is_marked_ready_over_REST_once_and_the_project_is_analysed_for_it()
    {
        // TASK-381: only Ready features are built, and REST had no way to make one Ready
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "Readied", spec: "# spec");
        using var added = JsonDocument.Parse(await (await AddFeature(client, token, id, "Login")).Content.ReadAsStringAsync());
        var feature = added.RootElement.GetProperty("id").GetString();
        var projects = factory.Services.GetRequiredService<DraCode.KoboldLair.Services.ProjectService>();
        projects.UpdateProjectStatus(id, DraCode.KoboldLair.Models.Projects.ProjectStatus.Completed);
        Task<HttpResponseMessage> Ready(string? f, string by) =>
            client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/projects/{id}/features/{f}/ready", by));

        (await Ready(feature, MintToken(factory, UserB, OwnerScopes))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ready(feature, MintToken(factory, UserA, "view_own"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Ready("no-such-feature", token)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        projects.GetProject(id)!.Status.Should().Be(DraCode.KoboldLair.Models.Projects.ProjectStatus.Completed);

        var ready = await Ready(feature, token);
        ready.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await ready.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("feature").GetProperty("status").GetString().Should().Be("Ready");
        body.RootElement.GetProperty("analysis").GetString().Should().Contain("60 seconds");
        projects.GetProject(id)!.Status.Should().Be(DraCode.KoboldLair.Models.Projects.ProjectStatus.SpecificationModified);
        (await factory.Services.GetRequiredService<DraCode.KoboldLair.Services.SpecificationService>().LoadByNameAsync("Readied"))!
            .Features.Single().Status.Should().Be(DraCode.KoboldLair.Models.Tasks.FeatureStatus.Ready);
        (await Ready(feature, token)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData(" ", "d")]
    [InlineData("Login", " ")]
    [InlineData(null, "d")]
    public async Task A_feature_without_a_name_or_description_is_refused(string? name, string description)
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "Blank", spec: "# spec");

        (await AddFeature(client, token, id, name!, description)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AddFeature(client, token, id, new string('x', 201))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await FeatureNames(client, token, id)).Should().BeEmpty();
    }

    private static async Task<List<string>> FeatureNames(HttpClient client, string token, string id)
    {
        var list = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/features", token));
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray().Select(f => f.GetProperty("name").GetString()!).ToList();
    }

    private static Task<HttpResponseMessage> AddFeature(HttpClient client, string token, string id, string name, string description = "d") =>
        client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/projects/{id}/features", token, new { name, description }));

    [Fact]
    public async Task Concurrent_feature_adds_on_one_project_all_land()
    {
        // TASK-075: each request loads the features, adds one and saves; without a guard the later save drops the others
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "Busy", spec: "# spec");
        var names = Enumerable.Range(1, 20).Select(i => $"F{i}").ToList();

        var responses = await Task.WhenAll(names.Select(n => AddFeature(client, token, id, n)));

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Created);
        (await FeatureNames(client, token, id)).Should().BeEquivalentTo(names);
    }

    [Fact]
    public async Task Concurrent_feature_adds_and_deletes_on_one_project_all_land()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "Churn", spec: "# spec");
        var doomed = new List<string>();
        for (var i = 1; i <= 8; i++)
        {
            using var doc = JsonDocument.Parse(await (await AddFeature(client, token, id, $"Old{i}")).Content.ReadAsStringAsync());
            if (i % 2 == 0) doomed.Add(doc.RootElement.GetProperty("id").GetString()!);
        }

        await Task.WhenAll(
            doomed.Select(f => client.SendAsync(Authed(HttpMethod.Delete, $"/api/v1/projects/{id}/features/{f}", token)))
                .Concat(Enumerable.Range(1, 8).Select(i => AddFeature(client, token, id, $"New{i}"))));

        (await FeatureNames(client, token, id)).Should().BeEquivalentTo(
            new[] { "Old1", "Old3", "Old5", "Old7" }.Concat(Enumerable.Range(1, 8).Select(i => $"New{i}")));
    }

    [Fact]
    public async Task Specification_updates_racing_feature_adds_lose_neither_the_features_nor_the_version()
    {
        // A feature save from a stale load would write back an older version and hash than the specification's
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "Racing", spec: "# spec v1");

        await Task.WhenAll(
            Enumerable.Range(2, 5).Select(v => client.SendAsync(Authed(HttpMethod.Put, $"/api/v1/projects/{id}/specification", token,
                    new { content = $"# spec v{v}" })))
                .Concat(Enumerable.Range(1, 10).Select(i => AddFeature(client, token, id, $"F{i}"))));

        (await FeatureNames(client, token, id)).Should().HaveCount(10);
        var spec = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/specification", token));
        using var doc = JsonDocument.Parse(await spec.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("version").GetInt32().Should().Be(6, "created at 1, then five updates");
        doc.RootElement.GetProperty("contentHash").GetString().Should().Be(
            DraCode.KoboldLair.Models.Projects.Specification.ComputeHash(doc.RootElement.GetProperty("content").GetString()!),
            "the stored hash is the stored text's");
    }

    [Fact]
    public async Task Tasks_list_is_empty_and_unknown_task_is_404()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);

        var id = await CreateProject(client, token, "Tasks");

        var list = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/tasks", token));
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
            doc.RootElement.GetArrayLength().Should().Be(0);

        var unknown = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/tasks/{Guid.NewGuid()}", token));
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_task_view_carries_its_handoff_note()
    {
        // TASK-274: what a finished task left for the tasks that depend on it is shown with it
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var projectId = await CreateProject(client, token, "Handoff");
        var taskRepo = factory.Services.GetRequiredService<ITaskRepository>();
        var taskId = await taskRepo.AddTaskAsync(projectId, "backend", new TaskRecord
        {
            Task = "[api-1] Users API", ProjectId = projectId, Status = TaskStatus.Done,
            HandoffNote = "## Interface\n- GET /api/users"
        });

        var view = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/tasks/{taskId}", token));

        view.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await view.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("handoffNote").GetString().Should().Be("## Interface\n- GET /api/users");
    }

    [Fact]
    public async Task Retry_resets_a_failed_task_and_priority_override_persists()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);

        var projectId = await CreateProject(client, token, "Exec");

        // Seed a Failed task directly via the repository (no Drake/LLM in tests).
        var taskRepo = factory.Services.GetRequiredService<ITaskRepository>();
        var taskId = await taskRepo.AddTaskAsync(projectId, "backend",
            new TaskRecord { Task = "do thing", ProjectId = projectId, Status = TaskStatus.Failed, ErrorMessage = "boom" });

        var retry = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/tasks/{taskId}/retry", token));
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        (await taskRepo.GetByIdAsync(taskId))!.Status.Should().Be(TaskStatus.Unassigned);

        var prio = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/tasks/{taskId}/priority", token,
            new { priority = "critical" }));
        prio.StatusCode.Should().Be(HttpStatusCode.OK);
        (await taskRepo.GetByIdAsync(taskId))!.Priority.Should().Be(TaskPriority.Critical);
    }

    [Fact]
    public async Task Cancel_moves_a_task_to_cancelled_in_its_task_file_and_the_views_speak_the_lifecycle_vocabulary()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var other = MintToken(factory, UserB, OwnerScopes);
        var projectId = await CreateProject(client, token, "Cancelling");

        var projectRepo = factory.Services.GetRequiredService<IProjectRepository>();
        var project = projectRepo.GetById(projectId)!;
        var file = Path.Combine(project.Paths.Output, "tasks", "backend-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tracker = new TaskTracker();
        var open = tracker.AddTask("[api-1] Build the API");
        var waiting = tracker.AddTask("[api-2] Use the API (depends on: api-1)");
        var done = tracker.AddTask("[api-3] Docs");
        tracker.UpdateTask(done, TaskStatus.Done, "documentation");
        tracker.SaveToFile(file);
        project.Paths.TaskFiles["backend"] = file;
        await projectRepo.UpdateAsync(project);
        var taskRepo = factory.Services.GetRequiredService<ITaskRepository>();
        foreach (var t in new[] { open, waiting, done })
            await taskRepo.AddTaskAsync(projectId, "backend", new TaskRecord { Id = t.Id, Task = t.Task, ProjectId = projectId,
                Status = t.Status, Dependencies = t.Dependencies });

        (await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/tasks/{open.Id}/cancel", other, new { reason = "x" })))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "another owner's task");
        var cancel = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/tasks/{open.Id}/cancel", token, new { reason = "out of scope now" }));
        cancel.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/tasks/{done.Id}/cancel", token, new { })))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "a done task stays done");

        var reloaded = new TaskTracker();
        reloaded.LoadFromFile(file);
        reloaded.GetTaskById(open.Id)!.Status.Should().Be(TaskStatus.Cancelled, "Drake works from the task file");
        (await taskRepo.GetByIdAsync(open.Id))!.Status.Should().Be(TaskStatus.Cancelled);

        var list = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{projectId}/tasks", token));
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var byId = doc.RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);
        byId[open.Id].GetProperty("state").GetString().Should().Be("cancelled");
        byId[done.Id].GetProperty("state").GetString().Should().Be("done");
        byId[waiting.Id].GetProperty("state").GetString().Should().Be("to do");
        byId[waiting.Id].GetProperty("blocked").GetString().Should().Be("waits on cancelled task api-1");
        byId[done.Id].GetProperty("blocked").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Retry_resets_the_task_in_the_task_file_Drake_works_from()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var projectId = await CreateProject(client, token, "FileRetry");

        // The task as Drake keeps it: in the area's task file, with its row in the store.
        var projectRepo = factory.Services.GetRequiredService<IProjectRepository>();
        var project = projectRepo.GetById(projectId)!;
        var file = Path.Combine(project.Paths.Output, "tasks", "backend-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tracker = new TaskTracker();
        var failed = tracker.AddTask("Build the API");
        tracker.UpdateTask(failed, TaskStatus.Failed, "csharp");
        tracker.SetError(failed, "compile error");
        tracker.SaveToFile(file);
        project.Paths.TaskFiles["backend"] = file;
        await projectRepo.UpdateAsync(project);
        var taskRepo = factory.Services.GetRequiredService<ITaskRepository>();
        await taskRepo.AddTaskAsync(projectId, "backend",
            new TaskRecord { Id = failed.Id, Task = failed.Task, ProjectId = projectId, Status = TaskStatus.Failed, ErrorMessage = "compile error" });

        var retry = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/tasks/{failed.Id}/retry", token));

        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        var reloaded = new TaskTracker();
        reloaded.LoadFromFile(file);
        reloaded.GetTaskById(failed.Id)!.Status.Should().Be(TaskStatus.Unassigned, "Drake loads the task file, not the store row");
        (await taskRepo.GetByIdAsync(failed.Id))!.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task Priority_is_set_in_the_task_file_Drake_works_from_and_a_Done_task_is_refused()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var projectId = await CreateProject(client, token, "FilePriority");

        var projectRepo = factory.Services.GetRequiredService<IProjectRepository>();
        var project = projectRepo.GetById(projectId)!;
        var file = Path.Combine(project.Paths.Output, "tasks", "backend-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tracker = new TaskTracker();
        var open = tracker.AddTask("Build the API", TaskPriority.Normal);
        var done = tracker.AddTask("Write the README", TaskPriority.Low);
        tracker.UpdateTask(done, TaskStatus.Done, "documentation");
        tracker.SaveToFile(file);
        project.Paths.TaskFiles["backend"] = file;
        await projectRepo.UpdateAsync(project);
        var taskRepo = factory.Services.GetRequiredService<ITaskRepository>();
        foreach (var t in tracker.GetAllTasks())
            await taskRepo.AddTaskAsync(projectId, "backend",
                new TaskRecord { Id = t.Id, Task = t.Task, ProjectId = projectId, Status = t.Status, Priority = t.Priority });

        var set = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/tasks/{open.Id}/priority", token, new { priority = "critical" }));

        set.StatusCode.Should().Be(HttpStatusCode.OK);
        var reloaded = new TaskTracker();
        reloaded.LoadFromFile(file);
        reloaded.GetTaskById(open.Id)!.Priority.Should().Be(TaskPriority.Critical, "Drake loads the task file, not the store row");
        (await taskRepo.GetByIdAsync(open.Id))!.Priority.Should().Be(TaskPriority.Critical);

        var refused = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/tasks/{done.Id}/priority", token, new { priority = "high" }));
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await taskRepo.GetByIdAsync(done.Id))!.Priority.Should().Be(TaskPriority.Low);

        var bad = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/tasks/{open.Id}/priority", token, new { priority = "7" }));
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Retry_on_non_failed_task_returns_400()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);

        var projectId = await CreateProject(client, token, "NoRetry");
        var taskRepo = factory.Services.GetRequiredService<ITaskRepository>();
        var taskId = await taskRepo.AddTaskAsync(projectId, "backend",
            new TaskRecord { Task = "ok", ProjectId = projectId, Status = TaskStatus.Unassigned });

        var retry = await client.SendAsync(Authed(HttpMethod.Post, $"/api/v1/tasks/{taskId}/retry", token));
        retry.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Plans_list_is_empty_for_a_fresh_project()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);

        var id = await CreateProject(client, token, "Plans");

        var list = await client.SendAsync(Authed(HttpMethod.Get, $"/api/v1/projects/{id}/plans", token));
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        doc.RootElement.GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Patch_agent_switches_the_owners_project_Drake_off_and_on()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "DrakeSwitch");
        var repo = factory.Services.GetRequiredService<IProjectRepository>();

        var off = await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/agents/drake", token, new { enabled = false }));
        off.StatusCode.Should().Be(HttpStatusCode.OK);
        repo.IsAgentEnabled(id, "drake").Should().BeFalse();

        var on = await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/agents/Drake", token, new { enabled = true }));
        on.StatusCode.Should().Be(HttpStatusCode.OK);
        repo.IsAgentEnabled(id, "drake").Should().BeTrue();
    }

    [Fact]
    public async Task Agents_a_person_switched_off_stay_off_after_a_restart()
    {
        string id;
        string[] agents = ["wyrm", "wyvern", "drake"];
        using (var factory = CreateFactory())
        {
            var client = factory.CreateClient();
            var token = MintToken(factory, UserA, OwnerScopes);
            id = await CreateProject(client, token, "SwitchedOff");
            foreach (var agent in agents)
                (await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/agents/{agent}", token, new { enabled = false })))
                    .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var restarted = CreateFactory();
        restarted.CreateClient();

        var repo = restarted.Services.GetRequiredService<IProjectRepository>();
        repo.GetById(id).Should().NotBeNull();
        agents.Where(a => repo.IsAgentEnabled(id, a)).Should().BeEmpty("all three off used to read as never configured");
    }

    [Fact]
    public async Task Patch_agent_on_another_users_project_returns_404_and_changes_nothing()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var id = await CreateProject(client, MintToken(factory, UserA, OwnerScopes), "NotYours");

        var resp = await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/agents/drake",
            MintToken(factory, UserB, OwnerScopes), new { enabled = false }));

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        factory.Services.GetRequiredService<IProjectRepository>().IsAgentEnabled(id, "drake").Should().BeTrue();
    }

    [Theory]
    [InlineData("dragon", "{\"enabled\":false}")]
    [InlineData("drake", "{}")]
    public async Task Patch_agent_rejects_an_unknown_type_or_a_missing_enabled(string type, string body)
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var token = MintToken(factory, UserA, OwnerScopes);
        var id = await CreateProject(client, token, "BadPatch");
        var req = Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/agents/{type}", token);
        req.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        var resp = await client.SendAsync(req);

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Patch_agent_needs_a_token_and_manage_projects()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var id = await CreateProject(client, MintToken(factory, UserA, OwnerScopes), "Guarded");

        var anonymous = await client.PatchAsJsonAsync($"/api/v1/projects/{id}/agents/drake", new { enabled = false });
        var viewOnly = await client.SendAsync(Authed(HttpMethod.Patch, $"/api/v1/projects/{id}/agents/drake",
            MintToken(factory, UserA, "view_own"), new { enabled = false }));

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        viewOnly.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
