using System.Diagnostics;
using System.Text.Json;

namespace DraCode.KoboldLair.Discovery;

public enum DaemonStatusKind { NotRunning, Running, Stale }

/// <summary>What <see cref="DaemonState.Inspect"/> found.</summary>
public sealed record DaemonStatus(DaemonStatusKind Kind, DaemonState? State);

/// <summary>
/// <c>daemon.json</c> (TASK-047, TASK-048): written by the daemon once it listens, readable by its owner only (it holds
/// the token), removed when it stops gracefully.
/// </summary>
public sealed class DaemonState
{
    // Source-generated (no reflection), so a trimmed or AOT-compiled client, or a .NET 10 file-based program, reads it
    // too. Relaxed escaping: a local file a person may read, so "1.0.0+abc" stays as written rather than "+".
    private static readonly JsonSerializerOptions Json = new(DaemonStateJsonContext.Default.Options)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<DaemonState> DaemonStateJson =>
        (System.Text.Json.Serialization.Metadata.JsonTypeInfo<DaemonState>)Json.GetTypeInfo(typeof(DaemonState));

    public int Pid { get; set; }
    public DateTime StartedAt { get; set; }

    /// <summary>The addresses the server bound, for <c>--status</c>'s request to <c>GET /</c>.</summary>
    public List<string> Addresses { get; set; } = [];

    /// <summary>The port it listens on, taken from the first bound address: a free one unless an address was configured.</summary>
    public int Port { get; set; }

    /// <summary>A random secret made for this start (32 bytes, base64url). TASK-049 decides how a client presents it.</summary>
    public string? Token { get; set; }

    /// <summary>The OS user the daemon runs as.</summary>
    public string? OwnerUser { get; set; }

    /// <summary>The server build that runs (its informational version), so a newer client can tell a stale daemon.</summary>
    public string? ServerVersion { get; set; }

    /// <summary>This server build's version, as <see cref="ServerVersion"/> records it.</summary>
    public static string CurrentServerVersion { get; } =
        typeof(DaemonState).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
        ?? typeof(DaemonState).Assembly.GetName().Version?.ToString() ?? "unknown";

    /// <summary>The daemon's shutdown budget, which <c>--stop</c> waits out (plus a margin) before it kills the process.</summary>
    public int ShutdownTimeoutSeconds { get; set; } = 30;

    public static DaemonState? Read(DaemonPaths paths)
    {
        // Opened sharing everything, so a reader never blocks the daemon swapping in a new file; a read that meets the
        // swap (a sharing violation on Windows) is tried again a few times before it reads as no file
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(paths.StateFile, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return JsonSerializer.Deserialize(reader.ReadToEnd(), DaemonStateJson);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (JsonException) { return null; }
            catch (IOException) when (attempt < 10) { Thread.Sleep(25); }
            catch (IOException) { return null; }
        }
    }

    /// <summary>
    /// Written owner-only to a temporary file and moved into place, so a reader never sees half of it and nobody else
    /// ever sees the token.
    /// </summary>
    public static void Write(DaemonPaths paths, DaemonState state)
    {
        paths.EnsureHome();
        var temp = paths.StateFile + ".tmp";
        DaemonStateFileSecurity.WriteOwnerOnly(temp, JsonSerializer.Serialize(state, DaemonStateJson));
        File.Move(temp, paths.StateFile, overwrite: true);
    }

    public static void Remove(DaemonPaths paths)
    {
        try { File.Delete(paths.StateFile); } catch (IOException) { }
    }

    /// <summary>
    /// Running when the state file names a live process that started no later than the daemon recorded (a later one is
    /// another program that took the pid of a daemon that died); Stale when the file names anything else.
    /// </summary>
    public static DaemonStatus Inspect(DaemonPaths paths)
    {
        var state = Read(paths);
        if (state == null)
            return new DaemonStatus(DaemonStatusKind.NotRunning, null);
        return new DaemonStatus(IsAlive(state) ? DaemonStatusKind.Running : DaemonStatusKind.Stale, state);
    }

    private static bool IsAlive(DaemonState state)
    {
        try
        {
            using var process = Process.GetProcessById(state.Pid);
            return !process.HasExited && process.StartTime.ToUniversalTime() <= state.StartedAt.AddSeconds(1);
        }
        catch (ArgumentException) { return false; } // no such process
        catch (InvalidOperationException) { return false; } // it exited meanwhile
    }
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web, WriteIndented = true)]
[System.Text.Json.Serialization.JsonSerializable(typeof(DaemonState))]
internal sealed partial class DaemonStateJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
