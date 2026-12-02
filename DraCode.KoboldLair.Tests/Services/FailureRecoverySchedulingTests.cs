using Birko.BackgroundJobs;
using Birko.BackgroundJobs.Hosting;
using Birko.BackgroundJobs.Processing;
using Birko.Time;
using DraCode.KoboldLair.Server.Jobs;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The server's background jobs run on Birko's hosting (TASK-136): <c>AddBackgroundJobs</c> starts the processor and the
/// recurring scheduler, and <c>AddRecurringJob</c> puts <see cref="FailureRecoveryJob"/> on it every five minutes. The job
/// is resolved from its own DI scope when it runs. The server keeps no hosted-service bridges of its own.
/// </summary>
public class FailureRecoverySchedulingTests : IDisposable
{
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "kl-jobs-tests", Guid.NewGuid().ToString("N"));
    private List<ServiceDescriptor> _registered = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_projects, recursive: true); } catch { }
    }

    private WebApplicationFactory<Program> Host() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["KoboldLair:ProjectsPath"] = _projects,
            }));
            builder.ConfigureTestServices(services =>
            {
                _registered = services.ToList(); // what the server registered, before the test host drops its hosted services
                services.RemoveAll<IHostedService>();
            });
        });

    /// <summary>Runs the scheduler's loop for a moment, so it looks at the clock once.</summary>
    private static async Task TickAsync(RecurringJobScheduler scheduler)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await scheduler.RunAsync(stop.Token);
    }

    [Fact]
    public void The_server_runs_Birkos_processor_and_scheduler_and_no_bridges_of_its_own()
    {
        using var host = Host();
        _ = host.Services; // builds the host

        var hosted = _registered.Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType).Where(t => t != null).ToList();

        hosted.Should().Contain(typeof(BackgroundJobProcessorHostedService)).And.Contain(typeof(RecurringJobSchedulerHostedService));
        typeof(FailureRecoveryJob).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(FailureRecoveryJob).Namespace && t.Name.EndsWith("HostedService"))
            .Should().BeEmpty("the server's own bridges are gone");
    }

    [Fact]
    public async Task Failure_recovery_is_enqueued_every_five_minutes_and_runs_from_its_own_scope()
    {
        using var host = Host();
        var registration = host.Services.GetServices<RecurringJobRegistration>().Should()
            .ContainSingle(r => r.Name == "failure-recovery").Subject;
        var clock = new TestDateTimeProvider();
        var queue = new InMemoryJobQueue(clock);
        var scheduler = new RecurringJobScheduler(queue, clock);
        registration.Apply(scheduler);

        clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        await TickAsync(scheduler);
        (await queue.GetByStatusAsync(JobStatus.Pending)).Should().BeEmpty("not yet five minutes");

        clock.Advance(TimeSpan.FromSeconds(1));
        await TickAsync(scheduler);
        var job = (await queue.GetByStatusAsync(JobStatus.Pending)).Should().ContainSingle().Subject;
        job.JobType.Should().Contain(nameof(FailureRecoveryJob));

        var result = await host.Services.GetRequiredService<IJobExecutor>().ExecuteAsync(job);
        result.Success.Should().BeTrue(result.ToString());
    }
}
