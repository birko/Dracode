using DraCode.KoboldLair.Discovery;
using System.Diagnostics;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Server.Daemon;

/// <summary>
/// The server running as the daemon (<see cref="DaemonCommandLine.RunFlag"/>, TASK-047): it holds the per-user lock,
/// resolves a relative projects path against its content root (its working directory is its home, not the folder it
/// was started from), writes <c>daemon.json</c> once it listens, stops gracefully on <c>--stop</c> and then removes
/// the state file and the lock.
/// </summary>
public static class DaemonHost
{
    /// <summary>
    /// The projects path made absolute against the content root, as a foreground run from that folder resolves it.
    /// </summary>
    public static string AbsoluteProjectsPath(string? configured, string contentRoot) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? "./projects" : configured, contentRoot);

    /// <summary>
    /// Where the daemon listens when nothing says otherwise (TASK-048): a free loopback port. Any configured address
    /// (<c>urls</c> / <c>ASPNETCORE_URLS</c> / <c>--urls</c>, <c>http_ports</c>, <c>https_ports</c>, Kestrel endpoints)
    /// is kept, and then null is returned.
    /// </summary>
    public static string? DefaultUrls(IConfiguration configuration)
    {
        var configured = new[] { "urls", "http_ports", "https_ports" }.Any(k => !string.IsNullOrWhiteSpace(configuration[k]))
            || configuration.GetSection("Kestrel:Endpoints").GetChildren().Any();
        return configured ? null : "http://127.0.0.1:0";
    }

    public const long DefaultLogMaxBytes = 10 * 1024 * 1024;
    public const int DefaultLogRetainedFiles = 3;

    public static void Configure(WebApplicationBuilder builder, DaemonPaths paths, DaemonLock daemonLock)
    {
        var contentRoot = builder.Environment.ContentRootPath;
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["KoboldLair:ProjectsPath"] = AbsoluteProjectsPath(builder.Configuration["KoboldLair:ProjectsPath"], contentRoot),
        });

        // No console: the daemon's log is its file, rolled by size (KoboldLair:Daemon:LogMaxBytes, 10 MB; LogRetainedFiles,
        // 3 generations). A line the file cannot take is dropped and reported once, in daemon.log.errors beside it.
        builder.Logging.ClearProviders();
        builder.Logging.AddBirkoRollingFile(paths.LogFile, log =>
        {
            log.MaxFileBytes = builder.Configuration.GetValue<long?>("KoboldLair:Daemon:LogMaxBytes") ?? DefaultLogMaxBytes;
            log.RetainedFiles = builder.Configuration.GetValue<int?>("KoboldLair:Daemon:LogRetainedFiles") ?? DefaultLogRetainedFiles;
            log.OnWriteError = ex => File.AppendAllText(paths.LogFile + ".errors", $"{DateTime.UtcNow:O} {ex.Message}{Environment.NewLine}");
        });

        if (DefaultUrls(builder.Configuration) is { } urls)
            builder.WebHost.UseUrls(urls);

        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton<DaemonToken>();
        builder.Services.AddSingleton(daemonLock);
        builder.Services.AddHostedService<DaemonStateService>();
    }
}

/// <summary>Writes the state file once the server listens; on Windows waits for <c>--stop</c>'s event.</summary>
internal sealed class DaemonStateService(
    DaemonPaths paths,
    DaemonLock daemonLock,
    DaemonToken token,
    IServer server,
    IHostApplicationLifetime lifetime,
    IOptions<HostOptions> hostOptions,
    ILogger<DaemonStateService> logger) : IHostedService
{
    private EventWaitHandle? _stopEvent;
    private RegisteredWaitHandle? _stopWait;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            _stopEvent = new EventWaitHandle(false, EventResetMode.AutoReset, paths.StopEventName);
            _stopWait = ThreadPool.RegisterWaitForSingleObject(_stopEvent, (_, _) =>
            {
                logger.LogInformation("Daemon stop requested");
                lifetime.StopApplication();
            }, null, Timeout.Infinite, executeOnlyOnce: true);
        }

        lifetime.ApplicationStarted.Register(() =>
        {
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses.ToList() ?? [];
            DaemonState.Write(paths, new DaemonState
            {
                Pid = Environment.ProcessId,
                StartedAt = DateTime.UtcNow,
                Addresses = addresses,
                Port = addresses.Select(a => Uri.TryCreate(a, UriKind.Absolute, out var uri) ? uri.Port : 0).FirstOrDefault(),
                Token = token.Value,
                OwnerUser = Environment.UserName,
                ServerVersion = DaemonState.CurrentServerVersion,
                ShutdownTimeoutSeconds = (int)Math.Ceiling(hostOptions.Value.ShutdownTimeout.TotalSeconds),
            });
            logger.LogInformation("Daemon running (pid {Pid}) on {Addresses}", Environment.ProcessId, string.Join(", ", addresses));
        });

        // After every hosted service has stopped (the drain), so the state file goes last
        lifetime.ApplicationStopped.Register(() =>
        {
            if (DaemonState.Read(paths)?.Pid == Environment.ProcessId)
                DaemonState.Remove(paths);
            _stopWait?.Unregister(null);
            _stopEvent?.Dispose();
            daemonLock.Dispose();
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
