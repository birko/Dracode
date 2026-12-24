using System.Text;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Writes a text file through a temp file swapped in (Birko's <c>AtomicFile</c>), so a kill mid-write leaves the old
    /// file or the new one whole, never a cut-off one. <c>File.WriteAllText</c> truncates the file in place first. Used
    /// for the task files (TASK-291) and the plan files, their index, the conversation checkpoints and the planning
    /// context (TASK-314), the features sidecar and the lasting records (TASK-343). Windows refuses the swap while anyone
    /// has the file open, so it is tried again for a moment (<see cref="Attempts"/>) before the write fails.
    /// </summary>
    internal static class AtomicText
    {
        private const int Attempts = 10;
        private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(20);

        public static void Write(string path, string text)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    Birko.Helpers.AtomicFile.Write(path, s => s.Write(Encoding.UTF8.GetBytes(text)));
                    return;
                }
                catch (Exception ex) when (attempt < Attempts && IsHeldOpen(ex, path)) { Thread.Sleep(Pause); }
            }
        }

        public static async Task WriteAsync(string path, string text)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await Birko.Helpers.AtomicFile.WriteAsync(path, s => s.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask());
                    return;
                }
                catch (Exception ex) when (attempt < Attempts && IsHeldOpen(ex, path)) { await Task.Delay(Pause); }
            }
        }

        private static bool IsHeldOpen(Exception ex, string path) =>
            OperatingSystem.IsWindows() && ex is (UnauthorizedAccessException or IOException) and not DirectoryNotFoundException
            && File.Exists(path);
    }
}
