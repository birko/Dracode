namespace DraCode.KoboldLair.Models.Projects
{
    /// <summary>
    /// A project's public preview (TASK-143, FEATURE-026 D23): its built files, copied to <c>Previews:Path/&lt;Name&gt;/</c>
    /// and served by a separate static server at <c>https://&lt;Name&gt;.&lt;preview domain&gt;/</c>. Null on the project
    /// while unpublished.
    /// </summary>
    public class ProjectPreview
    {
        /// <summary>The subdomain: the project's name and a random suffix, kept across republishes until Unpublish.</summary>
        public string Name { get; set; } = "";

        /// <summary>The published folder, relative to the project's workspace ("" for the workspace itself).</summary>
        public string SourceFolder { get; set; } = "";

        public DateTime PublishedAt { get; set; }
        public long Bytes { get; set; }
        public int Files { get; set; }

        /// <summary>When the owner is next reminded the preview is public; null once reminded, until Keep or a republish.</summary>
        public DateTime? RemindAt { get; set; }
    }
}
