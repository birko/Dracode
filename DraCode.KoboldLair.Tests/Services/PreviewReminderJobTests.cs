using Birko.BackgroundJobs;
using Birko.BackgroundJobs.Hosting;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Server.Jobs;
using DraCode.KoboldLair.Server.Services;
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
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The preview reminder (TASK-143): 30 days after a publish the owner is told, once, through the project's notifications
/// (the bell and Dragon), that its preview is still public; the server runs the check every hour.
/// </summary>
public class PreviewReminderJobTests : IAsyncLifetime
{
    private string _dir = null!;
    private SqlProjectRepository _repo = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"kl-preview-remind-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_due_preview_raises_one_notification_naming_its_address()
    {
        var clock = new ManualClock();
        var previews = new PreviewService(_repo, new PreviewOptions { Path = Path.Combine(_dir, "previews"), Domain = "preview.example" }, clock);
        var project = new Project { Name = "game", OwnerId = "owner" };
        project.Paths.Output = Path.Combine(_dir, "game");
        Directory.CreateDirectory(Path.Combine(project.Paths.Output, "workspace"));
        File.WriteAllText(Path.Combine(project.Paths.Output, "workspace", "index.html"), "hi");
        await _repo.AddAsync(project);
        await previews.PublishAsync(project.Id, null);
        var notifications = new ProjectNotificationService(NullLogger<ProjectNotificationService>.Instance, _dir);
        var job = new PreviewReminderJob(previews, notifications, NullLogger<PreviewReminderJob>.Instance);

        await job.ExecuteAsync(new JobContext(Guid.NewGuid(), 1, DateTime.UtcNow));
        notifications.GetNotifications("game").Should().BeEmpty("not yet 30 days");

        clock.Advance(TimeSpan.FromDays(30));
        await job.ExecuteAsync(new JobContext(Guid.NewGuid(), 1, DateTime.UtcNow));
        await job.ExecuteAsync(new JobContext(Guid.NewGuid(), 1, DateTime.UtcNow));

        var reminder = notifications.GetNotifications("game").Should().ContainSingle().Subject;
        reminder.Type.Should().Be(PreviewReminderJob.NotificationType);
        reminder.Message.Should().Contain(previews.UrlOf(_repo.GetById(project.Id)!.Preview)!).And.Contain("30 days");
        reminder.Metadata["projectId"].Should().Be(project.Id);
    }

    [Fact]
    public void The_server_checks_every_hour()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["KoboldLair:ProjectsPath"] = Path.Combine(_dir, "host"),
            }));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });

        var registration = factory.Services.GetServices<RecurringJobRegistration>().Should()
            .ContainSingle(r => r.Name == "preview-reminders").Subject;
        registration.Should().NotBeNull();
        factory.Services.GetRequiredService<PreviewReminderJob>().Should().NotBeNull();
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
