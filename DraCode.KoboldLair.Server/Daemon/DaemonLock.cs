using DraCode.KoboldLair.Discovery;
namespace DraCode.KoboldLair.Server.Daemon;

/// <summary>
/// One daemon per user (TASK-047): <c>daemon.lock</c> held open with <see cref="FileShare.None"/> for the daemon's life.
/// The operating system releases it when the process ends, however it ends, so a crash never leaves it held.
/// </summary>
public sealed class DaemonLock : IDisposable
{
    private readonly FileStream _file;

    private DaemonLock(FileStream file) => _file = file;

    /// <summary>The lock, or null when another daemon holds it.</summary>
    public static DaemonLock? TryAcquire(DaemonPaths paths)
    {
        paths.EnsureHome();
        try
        {
            return new DaemonLock(new FileStream(paths.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 1, FileOptions.DeleteOnClose));
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose() => _file.Dispose();
}
