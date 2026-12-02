using System.Diagnostics;
using DraCode.KoboldLair.Discovery;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Daemon;

/// <summary>
/// Runs the real server executable against a scratch home and projects folder in the Testing environment, and never
/// leaves a daemon behind.
/// </summary>
public abstract class DaemonProcessTestBase : IDisposable
{
    protected readonly string Root = Path.Combine(Path.GetTempPath(), "kl-daemon-e2e", Guid.NewGuid().ToString("N"));
    protected string Home => Path.Combine(Root, "home");
    protected string Projects => Path.Combine(Root, "projects");
    protected DaemonPaths Paths => DaemonPaths.At(Home);

    /// <summary>The server project's folder, the content root a person running it from there would have.</summary>
    protected static readonly string ServerFolder =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "DraCode.KoboldLair.Server"));

    protected static readonly string ServerExecutable =
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "DraCode.KoboldLair.Server.exe" : "DraCode.KoboldLair.Server");

    public virtual void Dispose()
    {
        var state = DaemonState.Read(Paths);
        if (state != null)
            try { Process.GetProcessById(state.Pid).Kill(entireProcessTree: true); } catch { }
        try { Directory.Delete(Root, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    /// <summary>The environment every run gets: the scratch home and projects, Testing, no inherited address.</summary>
    protected Dictionary<string, string?> BaseEnvironment(Dictionary<string, string?>? extra = null)
    {
        var environment = new Dictionary<string, string?>
        {
            ["KOBOLDLAIR_HOME"] = Home,
            ["ASPNETCORE_ENVIRONMENT"] = "Testing",
            ["KoboldLair__ProjectsPath"] = Projects,
            ["ASPNETCORE_URLS"] = null,
            ["ASPNETCORE_HTTP_PORTS"] = null,
            ["ASPNETCORE_HTTPS_PORTS"] = null,
        };
        foreach (var (name, value) in extra ?? []) environment[name] = value;
        return environment;
    }

    protected Task<(int Code, string Output)> ServerAsync(params string[] args) =>
        ServerInAsync(ServerFolder, new() { ["ASPNETCORE_URLS"] = "http://127.0.0.1:0" }, args);

    /// <summary>Runs the server from <paramref name="folder"/> with <paramref name="environment"/> on top (null removes a variable).</summary>
    protected async Task<(int Code, string Output)> ServerInAsync(string folder, Dictionary<string, string?> environment, params string[] args)
    {
        var start = new ProcessStartInfo(ServerExecutable)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        foreach (var (name, value) in BaseEnvironment(environment))
            if (value is null) start.Environment.Remove(name); else start.Environment[name] = value;

        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await stdout + await stderr);
    }

    protected async Task StopAsync()
    {
        var stopped = await ServerAsync("--stop");
        stopped.Code.Should().Be(0, stopped.Output);
    }

    protected static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>A client of the daemon at <paramref name="state"/>'s port, carrying its token unless told otherwise.</summary>
    protected static HttpClient Client(DaemonState state, string? token = "use-state")
    {
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{state.Port}") };
        var bearer = token == "use-state" ? state.Token : token;
        if (bearer != null)
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        return http;
    }
}
