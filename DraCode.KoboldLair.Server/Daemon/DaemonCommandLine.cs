using DraCode.KoboldLair.Discovery;
namespace DraCode.KoboldLair.Server.Daemon;

public enum DaemonVerb { None, Spawn, Stop, Status, Run }

/// <summary>The daemon flags on <c>KoboldLair.Server</c> (TASK-047).</summary>
public static class DaemonCommandLine
{
    /// <summary>
    /// What <c>--daemon</c> starts the detached server with: run as the daemon (take the lock, write the state file, log
    /// to the file). Not meant to be typed.
    /// </summary>
    public const string RunFlag = "--daemon-run";

    public static DaemonVerb Parse(IReadOnlyList<string> args)
    {
        foreach (var arg in args)
            switch (arg)
            {
                case RunFlag: return DaemonVerb.Run;
                case "--daemon": return DaemonVerb.Spawn;
                case "--stop": return DaemonVerb.Stop;
                case "--status": return DaemonVerb.Status;
            }
        return DaemonVerb.None;
    }
}
