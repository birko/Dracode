using System.Text;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Writes a text file through a temp file swapped in (Birko's <c>AtomicFile</c>), so a kill mid-write leaves the old
    /// file or the new one whole, never a cut-off one. <c>File.WriteAllText</c> truncates the file in place first. Used
    /// for the task files (TASK-291) and the plan files, their index, the conversation checkpoints and the planning
    /// context (TASK-314).
    /// </summary>
    internal static class AtomicText
    {
        public static void Write(string path, string text) =>
            Birko.Helpers.AtomicFile.Write(path, s => s.Write(Encoding.UTF8.GetBytes(text)));

        public static Task WriteAsync(string path, string text) =>
            Birko.Helpers.AtomicFile.WriteAsync(path, s => s.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask());
    }
}
