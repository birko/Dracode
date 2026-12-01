using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Services.EventSourcing;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A specification keeps its history across reloads and restarts (TASK-226): its id is saved in the features sidecar and
/// is the same on every load; a change made outside Dragon's chat (the REST save, a definition) is recorded like one
/// Dragon makes; the history tool finds a specification this session did not load; and history recorded under the old
/// per-load ids is gathered under the stable id on first load (a stream that created the specification by name, and
/// every stream chained to it by content hashes).
/// </summary>
public class SpecificationHistoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"dracode_spec_history_{Guid.NewGuid():N}");
    private readonly SpecificationEventService _events;

    public SpecificationHistoryTests()
    {
        Directory.CreateDirectory(_root);
        var factory = DataStores.Create("InMemory", "");
        _events = new SpecificationEventService(factory.EventStore(), scan: factory.SpecificationEventScan());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private SpecificationService Specs() => new(_root) { EventService = _events };

    private async Task<List<string>> HistoryTypes(string specId) =>
        (await _events.GetSpecificationHistoryAsync(specId)).Select(e => e.EventType).ToList();

    [Fact]
    public async Task A_specifications_id_is_saved_and_the_same_on_every_load_and_after_a_restart()
    {
        await Specs().SaveContentAsync("shop", "# Shop\n");

        var first = (await Specs().LoadByNameAsync("shop"))!.Id;
        var second = (await Specs().LoadByNameAsync("shop"))!.Id;

        first.Should().NotBeNullOrEmpty();
        second.Should().Be(first);
        File.ReadAllText(Path.Combine(_root, "shop", "specification.features.json")).Should().Contain(first);
        var plain = new Specification();
        await SpecificationService.LoadFeaturesAsync(plain, Path.Combine(_root, "shop"));
        plain.Id.Should().Be(first, "every reader of the sidecar gets the saved id");
    }

    [Fact]
    public async Task Changes_made_outside_Dragon_are_recorded_and_kept_across_a_restart()
    {
        await Specs().SaveContentAsync("shop", "# Shop\n");
        await Specs().SaveContentAsync("shop", "# Shop\n\nSells tea.\n");
        await Specs().AppendDefinitionAsync("shop", "Which tea?", "Green tea");

        var id = (await Specs().LoadByNameAsync("shop"))!.Id;

        (await HistoryTypes(id)).Should().Equal("SpecificationCreated", "SpecificationUpdated", "SpecificationUpdated");
        (await _events.GetSpecificationHistoryAsync(id)).Last().EventData.Should().Contain("Green tea");
    }

    [Fact]
    public async Task History_recorded_under_the_old_per_load_ids_is_gathered_under_the_stable_id_once()
    {
        const string v1 = "# Shop\n", v2 = "# Shop\n\nSells tea.\n", v3 = "# Shop\n\nSells tea and cake.\n";
        // Before TASK-226: each Dragon session recorded under an id of its own
        await _events.RecordSpecificationCreatedAsync(Guid.NewGuid().ToString(), "shop", v1, "");
        var created = (await _events.FindEventsAsync("SpecificationCreated")).Single().AggregateGuid.ToString();
        await _events.RecordSpecificationUpdatedAsync(created, v2, Specification.ComputeHash(v1), 2);
        await _events.RecordSpecificationUpdatedAsync(Guid.NewGuid().ToString(), v3, Specification.ComputeHash(v2), 3); // a later session
        await _events.RecordSpecificationCreatedAsync(Guid.NewGuid().ToString(), "other", "# Other\n", ""); // another project
        await _events.RecordSpecificationUpdatedAsync(Guid.NewGuid().ToString(), "# Other\n\nMore.\n", Specification.ComputeHash(""), 2); // chained only by an empty spec
        Directory.CreateDirectory(Path.Combine(_root, "shop"));
        File.WriteAllText(Path.Combine(_root, "shop", "specification.md"), v3);
        File.WriteAllText(Path.Combine(_root, "shop", "specification.features.json"),
            "{ \"specificationVersion\": 3, \"specificationContentHash\": \"" + Specification.ComputeHash(v3) + "\", \"features\": [] }");

        var id = (await Specs().LoadByNameAsync("shop"))!.Id;

        var history = (await _events.GetSpecificationHistoryAsync(id)).ToList();
        history.Select(e => e.EventType).Should().Equal("SpecificationCreated", "SpecificationUpdated", "SpecificationUpdated");
        history.Select(e => e.Version).Should().Equal(1, 2, 3);
        history.Should().NotContain(e => e.EventData.Contains("Other"));
        (await Specs().LoadByNameAsync("shop"))!.Id.Should().Be(id);
        (await _events.GetSpecificationHistoryAsync(id)).Should().HaveCount(3, "the gathering runs once");
    }

    [Fact]
    public async Task A_stream_that_touched_one_of_its_features_is_gathered_even_when_its_hashes_do_not_chain()
    {
        // As the old Dragon tool recorded: an update's "previous" hash read after the bump, so it equals the new one
        var feature = new DraCode.KoboldLair.Models.Tasks.Feature { Name = "Ordering" };
        var first = Guid.NewGuid().ToString();
        await _events.RecordSpecificationCreatedAsync(first, "diner", "# Diner\n", "");
        await _events.RecordFeatureAddedAsync(first, feature);
        var later = Guid.NewGuid().ToString();
        await _events.RecordSpecificationUpdatedAsync(later, "# Diner v2\n", Specification.ComputeHash("# Diner v2\n"), 2);
        await _events.RecordFeatureModifiedAsync(later, feature.Id, "Ordering", "changed", null, null, null);
        await _events.RecordFeatureAddedAsync(Guid.NewGuid().ToString(), new DraCode.KoboldLair.Models.Tasks.Feature { Name = "Elsewhere" });
        var spec = new Specification { Name = "diner", Content = "# Diner v3\n" };
        spec.WithFeatures(f => f.Add(feature));

        var id = await _events.GatherHistoryAsync(spec);

        (await HistoryTypes(id.ToString())).Should().Equal("SpecificationCreated", "FeatureAdded", "SpecificationUpdated", "FeatureModified");
    }

    [Fact]
    public async Task A_change_through_Dragon_and_then_one_through_REST_chain_and_the_history_shows_their_details()
    {
        await Specs().SaveContentAsync("shop", "# Shop\n");
        var dragon = new SpecificationManagementTool(new Dictionary<string, Specification>(), projectsPath: _root, eventService: _events);

        var reply = await dragon.ExecuteAsync(".", new Dictionary<string, object>
            { ["action"] = "update", ["name"] = "shop", ["content"] = "# Shop\n\nSells tea.\n" });
        await Specs().SaveContentAsync("shop", "# Shop\n\nSells tea and cake.\n");

        reply.Should().NotStartWith("Error");
        var id = (await Specs().LoadByNameAsync("shop"))!.Id;
        var updates = (await _events.GetSpecificationHistoryAsync(id)).Where(e => e.EventType == "SpecificationUpdated")
            .Select(e => System.Text.Json.JsonDocument.Parse(e.EventData).RootElement).ToList();
        updates.Should().HaveCount(2);
        updates[0].GetProperty("previousContentHash").GetString().Should().Be(Specification.ComputeHash("# Shop\n"), "Dragon's change follows the created text");
        updates[1].GetProperty("previousContentHash").GetString().Should().Be(updates[0].GetProperty("newContentHash").GetString(),
            "the REST change follows Dragon's, which the sidecar kept");
        var history = await new SpecificationHistoryTool(new Dictionary<string, Specification>(), _events, Specs().LoadByNameAsync)
            .ExecuteAsync(".", new Dictionary<string, object> { ["name"] = "shop" });
        history.Should().Contain("| v2 — content updated |").And.Contain("| v3 — content updated |");
    }

    [Fact]
    public async Task The_history_tool_finds_a_specification_this_session_did_not_load()
    {
        await Specs().SaveContentAsync("shop", "# Shop\n");
        await Specs().SaveContentAsync("shop", "# Shop\n\nSells tea.\n");
        var specs = Specs();
        var tool = new SpecificationHistoryTool(new Dictionary<string, Specification>(), _events, specs.LoadByNameAsync);

        var reply = await tool.ExecuteAsync(".", new Dictionary<string, object> { ["name"] = "shop" });

        reply.Should().NotContain("not found").And.Contain("SpecificationCreated").And.Contain("SpecificationUpdated");
    }

    [Fact]
    public async Task Approving_a_specification_records_who_approved_it_in_its_history()
    {
        // TASK-233: nothing called RecordSpecificationApprovedAsync, so an approval left no trace in the history
        var spec = await Specs().SaveContentAsync("shop", "# Shop\n");
        var (projects, _) = await ProjectsAsync();
        var project = projects.RegisterProject("shop", spec.FilePath, "owner-1");
        projects.SpecificationEvents = _events;

        (await projects.ApproveProjectAsync(project.Id, "github:4242")).Should().BeTrue();

        (await HistoryTypes(spec.Id)).Should().Equal("SpecificationCreated", "SpecificationApproved");
        var history = await new SpecificationHistoryTool(new Dictionary<string, Specification>(), _events, Specs().LoadByNameAsync)
            .ExecuteAsync(".", new Dictionary<string, object> { ["name"] = "shop" });
        history.Should().Contain("| SpecificationApproved |").And.Contain("By: github:4242");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    /// <summary>A project service over a test database in this test's folder.</summary>
    private async Task<(ProjectService Projects, SqlProjectRepository Repo)> ProjectsAsync()
    {
        var repo = new SqlProjectRepository(Path.Combine(_root, "koboldlair.db"));
        await repo.InitializeAsync();
        var config = new KoboldLairConfiguration { ProjectsPath = _root };
        var providers = new ProviderConfigurationService(Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderConfigurationService>.Instance,
            Microsoft.Extensions.Options.Options.Create(config), Path.Combine(_root, "user-settings.json"));
        var projects = new ProjectService(repo, new WyvernFactory(providers, repo, config),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProjectService>.Instance,
            new GitService(Microsoft.Extensions.Logging.Abstractions.NullLogger<GitService>.Instance), config);
        return (projects, repo);
    }

    [Fact]
    public async Task The_project_row_mirrors_the_id_from_registration_on_and_a_reset_keeps_it()
    {
        var specs = Specs();
        var spec = await specs.SaveContentAsync("shop", "# Shop\n");
        var repo = new SqlProjectRepository(Path.Combine(_root, "koboldlair.db"));
        await repo.InitializeAsync();
        var config = new KoboldLairConfiguration { ProjectsPath = _root };
        var providers = new ProviderConfigurationService(Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderConfigurationService>.Instance,
            Microsoft.Extensions.Options.Options.Create(config), Path.Combine(_root, "user-settings.json"));
        var projects = new ProjectService(repo, new WyvernFactory(providers, repo, config),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProjectService>.Instance,
            new GitService(Microsoft.Extensions.Logging.Abstractions.NullLogger<GitService>.Instance), config);

        var project = projects.RegisterProject("shop", spec.FilePath, "owner-1");
        repo.GetById(project.Id)!.Tracking.SpecificationId.Should().Be(spec.Id, "registration reads the saved id");

        var other = projects.RegisterProject("tea", Path.Combine(_root, "tea", "specification.md"), "owner-1");
        repo.GetById(other.Id)!.Tracking.SpecificationId.Should().BeNull("its specification has no id yet");
        _events.IdAssigned = projects.MirrorSpecificationIdAsync;
        var tea = await specs.SaveContentAsync("tea", "# Tea\n");
        repo.GetById(other.Id)!.Tracking.SpecificationId.Should().Be(tea.Id, "an id assigned later is mirrored");

        (await projects.ResetProjectAsync(project.Id)).Success.Should().BeTrue();
        repo.GetById(project.Id)!.Tracking.SpecificationId.Should().Be(spec.Id, "a reset keeps the specification, and so its id");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
