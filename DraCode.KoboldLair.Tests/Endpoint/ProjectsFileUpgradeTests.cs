using DraCode.KoboldLair.Data.Repositories;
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
/// TASK-406: the first start that finds a pre-database projects.json shows its projects at once, from the database the
/// server is configured for. They showed only after another restart, and on any other database than the default file never.
/// </summary>
public class ProjectsFileUpgradeTests : IDisposable
{
    private readonly string _projectsPath = Path.Combine(Path.GetTempPath(), "kl-upgrade-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_projectsPath, recursive: true); } catch { }
    }

    private WebApplicationFactory<Program> CreateFactory(string? connectionString)
    {
        var config = new Dictionary<string, string?>
        {
            ["KoboldLair:ProjectsPath"] = _projectsPath,
            ["KoboldLair:Data:SqLitePath"] = "koboldlair.db",
            ["KoboldLair:Data:ConnectionString"] = connectionString,
        };
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_first_start_shows_the_projects_from_the_configured_database(bool configured)
    {
        Directory.CreateDirectory(Path.Combine(_projectsPath, "shop", "tasks"));
        File.WriteAllText(Path.Combine(_projectsPath, "projects.json"), """
            [{ "id": "p1", "name": "Shop", "paths": { "taskFiles": { "backend": "./shop/tasks/backend-tasks.md" } },
               "timestamps": { "createdAt": "2026-02-04T07:00:00Z" } }]
            """);
        File.WriteAllText(Path.Combine(_projectsPath, "shop", "tasks", "backend-tasks.json"), """[{ "id": "t1", "task": "Build it" }]""");
        var database = configured ? Path.Combine(_projectsPath, "elsewhere.db") : null;

        using (var first = CreateFactory(database))
            first.Services.GetRequiredService<ProjectService>().GetAllProjects().Select(p => p.Name).Should().Equal("Shop");

        File.Exists(Path.Combine(_projectsPath, "koboldlair.db")).Should().Be(!configured, "nothing else is written to");
        File.Exists(Path.Combine(_projectsPath, "koboldlair.db.migrated")).Should().BeTrue();
        using var second = CreateFactory(database);
        second.Services.GetRequiredService<IProjectRepository>().GetAll().Should().ContainSingle()
            .Which.Timestamps.CreatedAt.Should().Be(new DateTime(2026, 2, 4, 7, 0, 0, DateTimeKind.Utc));
        (await second.Services.GetRequiredService<ITaskRepository>().GetByProjectAsync("p1")).Should().ContainSingle();
    }
}
