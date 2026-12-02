namespace DraCode.KoboldLair.Server.Daemon;

/// <summary>
/// Where a user's daemon keeps its files (TASK-047, FEATURE-020): <c>~/.koboldlair/</c>, or <c>KOBOLDLAIR_HOME</c> when
/// set. The daemon's working directory is this folder.
/// </summary>
public sealed record DaemonPaths(string Home)
{
    public string StateFile => Path.Combine(Home, "daemon.json");
    public string LockFile => Path.Combine(Home, "daemon.lock");
    public string LogFile => Path.Combine(Home, "daemon.log");

    /// <summary>Creates the home when missing; on Unix for its owner alone (0700).</summary>
    public void EnsureHome()
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(Home); // under the user profile, which is the user's alone
        else
            Directory.CreateDirectory(Home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public static DaemonPaths At(string home) => new(Path.GetFullPath(home));

    public static DaemonPaths Resolve(Func<string, string?>? environment = null)
    {
        var configured = (environment ?? Environment.GetEnvironmentVariable)("KOBOLDLAIR_HOME");
        return At(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".koboldlair")
            : configured);
    }

    /// <summary>
    /// The name of the event a Windows daemon waits on for <c>--stop</c>: one per home folder, in the session's
    /// namespace. Unix uses SIGTERM instead.
    /// </summary>
    public string StopEventName
    {
        get
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(Home.ToLowerInvariant())))[..16];
            return $@"Local\koboldlair-daemon-{hash}";
        }
    }
}
