namespace DraCode.KoboldLair.Models.Tasks
{
    /// <summary>
    /// A task file's JSON exists but is empty or does not parse (TASK-291, CR-18): a write cut off before the saves
    /// were atomic, or a hand edit. It is never read as an area with no tasks, which let the project finish without them.
    /// </summary>
    public sealed class TaskFileUnreadableException : IOException
    {
        public TaskFileUnreadableException(string path, Exception? inner = null)
            : base($"The task file {path} is empty or not valid JSON, so its tasks cannot be read" +
                   (inner != null ? $": {inner.Message}" : ""), inner)
        {
            FilePath = path;
        }

        /// <summary>The JSON file that could not be read.</summary>
        public string FilePath { get; }
    }
}
