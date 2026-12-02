using System.Diagnostics;
using System.Net.Http.Headers;

namespace DraCode.KoboldLair.Discovery;

/// <summary>A running local daemon: where to reach it and the token it lets in.</summary>
public sealed record DaemonInfo(Uri BaseAddress, string Token, int Pid, string? ServerVersion, DateTime StartedAt);

/// <summary>
/// What a client talks to: the local daemon, or a server it was told to use (<c>--server</c>). <see cref="Token"/> goes
/// in <c>Authorization: Bearer</c>, or in <c>?token=</c> for a socket.
/// </summary>
public sealed record ServerConnection(Uri BaseAddress, string? Token, bool IsLocalDaemon);

/// <summary>How <see cref="LocalDaemon.SpawnLocalDaemonAsync"/> starts the server.</summary>
public sealed class DaemonSpawnOptions
{
    /// <summary>The server executable (<c>DraCode.KoboldLair.Server</c>), run as <c>--daemon</c>.</summary>
    public required string ServerExecutable { get; init; }

    /// <summary>More arguments for the server (e.g. <c>--urls</c>).</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// The folder the server is started from, which becomes its content root (where its settings are read). Default:
    /// the executable's folder.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Variables set (or, with null, removed) for the server.</summary>
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();

    /// <summary>The daemon's home. Default: <see cref="DaemonPaths.Resolve"/>.</summary>
    public DaemonPaths? Paths { get; init; }

    /// <summary>How long to wait for a daemon to answer. Default 90 s.</summary>
    public TimeSpan Wait { get; init; } = TimeSpan.FromSeconds(90);
}

/// <summary>Thrown when no local daemon could be found or started.</summary>
public sealed class DaemonUnavailableException(string message) : Exception(message);

/// <summary>
/// Finding, starting and connecting to the user's local KoboldLair daemon (TASK-049, FEATURE-020), for the CLI and the
/// other .NET clients.
/// </summary>
public static class LocalDaemon
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The running daemon, or null: <c>daemon.json</c> must name a live process (not a reused pid) that answers
    /// <c>GET /</c> with its token. A stale file (after a kill) reads as none.
    /// </summary>
    public static async Task<DaemonInfo?> TryFindLocalDaemonAsync(DaemonPaths? paths = null, CancellationToken ct = default)
    {
        var status = DaemonState.Inspect(paths ?? DaemonPaths.Resolve());
        if (status.Kind != DaemonStatusKind.Running || status.State is not { Token: { } token } state)
            return null;
        var address = state.Addresses.Select(Reachable).FirstOrDefault();
        if (address == null)
            return null;

        try
        {
            using var http = new HttpClient { BaseAddress = address, Timeout = ProbeTimeout };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.GetAsync("/", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
        return new DaemonInfo(address, token, state.Pid, state.ServerVersion, state.StartedAt);
    }

    /// <summary>
    /// Starts <c>server --daemon</c> and returns the daemon that answers. When another start wins the per-user lock (two
    /// clients at once), this returns the winner's daemon.
    /// </summary>
    public static async Task<DaemonInfo> SpawnLocalDaemonAsync(DaemonSpawnOptions options, CancellationToken ct = default)
    {
        var paths = options.Paths ?? DaemonPaths.Resolve();
        var start = new ProcessStartInfo(options.ServerExecutable)
        {
            WorkingDirectory = options.WorkingDirectory ?? Path.GetDirectoryName(Path.GetFullPath(options.ServerExecutable)),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("--daemon");
        foreach (var argument in options.Arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in options.Environment)
            if (value is null) start.Environment.Remove(name); else start.Environment[name] = value;

        string output;
        using (var spawner = Process.Start(start) ?? throw new DaemonUnavailableException($"Could not run {options.ServerExecutable}."))
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(options.Wait);
            var stdout = spawner.StandardOutput.ReadToEndAsync(wait.Token);
            var stderr = spawner.StandardError.ReadToEndAsync(wait.Token);
            await spawner.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            output = (await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false)).Trim();
        }

        // Whatever the spawner reported (started, or already running after losing the race), take the daemon that answers
        var deadline = DateTime.UtcNow + options.Wait;
        while (true)
        {
            if (await TryFindLocalDaemonAsync(paths, ct).ConfigureAwait(false) is { } daemon)
                return daemon;
            if (DateTime.UtcNow >= deadline)
                throw new DaemonUnavailableException($"No KoboldLair daemon answered after starting one: {output} (log: {paths.LogFile})");
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What a client connects to. A named <paramref name="serverUrl"/> (<c>--server</c>) is used as it is, with
    /// <paramref name="token"/> (a JWT for that server); nothing local is read or started. Otherwise the local daemon,
    /// started when none runs.
    /// </summary>
    public static async Task<ServerConnection> ConnectAsync(string? serverUrl, string? token, DaemonSpawnOptions spawn,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(serverUrl))
            return new ServerConnection(new Uri(serverUrl, UriKind.Absolute), token, IsLocalDaemon: false);

        var daemon = await TryFindLocalDaemonAsync(spawn.Paths, ct).ConfigureAwait(false)
                     ?? await SpawnLocalDaemonAsync(spawn, ct).ConfigureAwait(false);
        return new ServerConnection(daemon.BaseAddress, daemon.Token, IsLocalDaemon: true);
    }

    /// <summary>A bound address as a client reaches it: a wildcard (every interface) through loopback.</summary>
    public static Uri Reachable(string address)
    {
        var reachable = address
            .Replace("://0.0.0.0", "://127.0.0.1").Replace("://[::]", "://127.0.0.1")
            .Replace("://+", "://127.0.0.1").Replace("://*", "://127.0.0.1");
        return new Uri(reachable.EndsWith('/') ? reachable : reachable + "/");
    }
}
