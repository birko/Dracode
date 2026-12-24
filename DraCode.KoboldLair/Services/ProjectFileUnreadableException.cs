namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// A project's features sidecar or its lasting records exist but do not parse (TASK-343): a write cut off before the
    /// saves were atomic, or a hand edit. Never read as an empty document, which the next save then wrote over it.
    /// </summary>
    public sealed class ProjectFileUnreadableException : IOException
    {
        public ProjectFileUnreadableException(string path, Exception? inner = null)
            : base($"{MessagePrefix}{Path.GetFileName(path)} is empty or not valid JSON, so it was not read and nothing was " +
                   "saved over it. Repair the file or restore it from a backup", inner)
        {
            FilePath = path;
        }

        /// <summary>How the message starts; a project error starting so is cleared once the file reads again.</summary>
        internal const string MessagePrefix = "The project's file ";

        /// <summary>The file that could not be read.</summary>
        public string FilePath { get; }
    }
}
