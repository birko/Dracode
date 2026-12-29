namespace DraCode.KoboldLair.Models.Projects
{
    /// <summary>
    /// Where a project's code is (TASK-179): an imported project's <c>SourcePath</c> when it exists, else <c>workspace/</c>
    /// in the project folder. The rule Drake applies when it gives a Kobold its working directory.
    /// </summary>
    public static class ProjectWorkspace
    {
        public static string For(Project project) =>
            ImportedSource(project) ?? Path.Combine(project.Paths.Output, "workspace");

        /// <summary>An imported project's source folder when it exists; null for any other project.</summary>
        public static string? ImportedSource(Project project) =>
            project.Metadata.TryGetValue("IsExistingProject", out var isExisting) && isExisting == "true" &&
            project.Metadata.TryGetValue("SourcePath", out var sourcePath) &&
            !string.IsNullOrEmpty(sourcePath) && Directory.Exists(sourcePath)
                ? sourcePath
                : null;

        /// <summary>
        /// Where the project's code is in a worktree of its repository (TASK-355): an imported project's source folder, which
        /// may be a subfolder of its repository, else <c>workspace/</c>.
        /// </summary>
        public static string InWorktree(Project? project, string worktreePath)
        {
            if (project == null || ImportedSource(project) is not { } source)
                return Path.Combine(worktreePath, "workspace");
            var inRepository = Path.GetRelativePath(RepositoryRoot(source), Path.GetFullPath(source));
            return inRepository == "." ? worktreePath : Path.Combine(worktreePath, inRepository);
        }

        /// <summary>
        /// Whether the project's features get branches, each worked on in its own worktree (TASK-355). Not when an imported
        /// project refers to code outside its repository: a worktree is deeper than the source, so those relative references
        /// would not resolve and nothing would build. Its tasks work in the source folder itself.
        /// </summary>
        public static bool HasFeatureBranches(Project project)
        {
            if (ImportedSource(project) is not { } source)
                return true;
            var root = RepositoryRoot(source);
            return project.ExternalProjectReferences.All(r =>
                string.IsNullOrEmpty(r.Path) || Birko.Helpers.PathHelper.IsUnderDirectory(Path.GetFullPath(r.Path), root));
        }

        /// <summary>The closest folder at or above <paramref name="folder"/> holding <c>.git</c>, else the folder itself.</summary>
        private static string RepositoryRoot(string folder)
        {
            folder = Path.GetFullPath(folder);
            for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            {
                var git = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(git) || File.Exists(git))
                    return dir.FullName;
            }
            return folder;
        }
    }
}
