using System.Diagnostics;
using System.Text.Json;

namespace DraCode.KoboldLair.Server.Daemon;

public enum DaemonStatusKind { NotRunning, Running, Stale }

/// <summary>What <see cref="DaemonState.Inspect"/> found.</summary>
public sealed record DaemonStatus(DaemonStatusKind Kind, DaemonState? State);

/// <summary>
/// <c>daemon.json</c> (TASK-047; TASK-048 adds the port, token, owner and version): written by the daemon once it
/// listens, removed when it stops gracefully.
/// </summary>
public sealed class DaemonState
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public int Pid { get; set; }
    public DateTime StartedAt { get; set; }

    /// <summary>The addresses the server bound, for <c>--status</c>'s request to <c>GET /</c>.</summary>
    public List<string> Addresses { get; set; } = [];

    /// <summary>The daemon's shutdown budget, which <c>--stop</c> waits out (plus a margin) before it kills the process.</summary>
    public int ShutdownTimeoutSeconds { get; set; } = 30;

    public static DaemonState? Read(DaemonPaths paths)
    {
        try { return JsonSerializer.Deserialize<DaemonState>(File.ReadAllText(paths.StateFile), Json); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException) { return null; }
    }

    /// <summary>Written to a temporary file and moved into place, so a reader never sees half of it.</summary>
    public static void Write(DaemonPaths paths, DaemonState state)
    {
        Directory.CreateDirectory(paths.Home);
        var temp = paths.StateFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, Json));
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
