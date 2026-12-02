using Birko.VersionControl.Git;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Wyrm's lasting records follow the specification (TASK-240): a record is in force only while its quoted source is in
/// the specification, and a changed specification of a project with the lifecycle layer goes back through Wyrm, which
/// retires what changed and records what is new, before Wyvern analyses it again.
/// </summary>
public class RecordsFollowTheSpecificationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_records_{Guid.NewGuid():N}");

    public RecordsFollowTheSpecificationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private const string Spec = "# Diner\n\n- Supported methods: **cash** or **card — only these two.**\n- Prices are in euros.\n";

    [Fact]
    public void Only_records_whose_source_is_still_in_the_specification_are_in_force()
    {
        var document = ProjectConventions.Merge(new ProjectConventionsDocument(), Spec,
            [
                new ProjectRecordDraft { Kind = "convention", Text = "Only cash and card", Source = "- Supported methods: **cash** or **card — only these two.**" },
                new ProjectRecordDraft { Kind = "convention", Text = "Prices in euros", Source = "Prices are in euros." },
            ], [], DateTime.UtcNow);
        var changed = "# Diner\n\n- Supported methods: cash, card or contactless phone.\n- Prices are in euros.\n";

        ProjectConventions.InForce(document, Spec).Select(e => e.Id).Should().Equal("CONV-1", "CONV-2");
        ProjectConventions.InForce(document, changed).Select(e => e.Id).Should().Equal(["CONV-2"], "CONV-1's source left the specification");
    }

    private ProjectService Projects(SqlProjectRepository repo)
    {
        var config = new KoboldLairConfiguration { ProjectsPath = _dir };
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        return new ProjectService(repo, new WyvernFactory(providers, repo, config), NullLogger<ProjectService>.Instance,
            new GitService(), config);
    }

    [Fact]
    public async Task A_changed_specification_goes_back_through_Wyrm_on_a_project_with_the_layer_and_straight_to_Wyvern_without()
    {
        var repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await repo.InitializeAsync();
        var projects = Projects(repo);
        var spec = Path.Combine(_dir, "diner", "specification.md");
        Directory.CreateDirectory(Path.GetDirectoryName(spec)!);
        File.WriteAllText(spec, Spec);
        var on = projects.RegisterProject("diner", spec, "o", lifecycleEnabled: true);
        var off = projects.RegisterProject("plain", Path.Combine(_dir, "plain", "specification.md"), "o", lifecycleEnabled: false);
        foreach (var p in new[] { on, off })
            projects.UpdateProjectStatus(p.Id, ProjectStatus.SpecificationModified);

        projects.RouteChangedSpecificationThroughWyrm(on.Id).Should().BeTrue();
        projects.RouteChangedSpecificationThroughWyrm(off.Id).Should().BeFalse();

        repo.GetById(on.Id)!.Status.Should().Be(ProjectStatus.New, "Wyrm takes up New projects, then Wyvern analyses as usual");
        repo.GetById(off.Id)!.Status.Should().Be(ProjectStatus.SpecificationModified, "no records to refresh: the re-analysis goes ahead");
    }
}
