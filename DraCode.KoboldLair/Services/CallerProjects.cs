using DraCode.KoboldLair.Models.Projects;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// The projects one person may see, and the only way Dragon's council looks a project up (TASK-360): a tool given this
    /// rather than <see cref="ProjectService"/> cannot reach another owner's. Asked again on every call, so a project
    /// created or removed meanwhile is seen as it is.
    /// </summary>
    public sealed class CallerProjects
    {
        private readonly Func<IReadOnlyList<Project>> _visible;
        private readonly Func<bool> _seesEverything;

        /// <param name="visible">The caller's projects; every project for an admin.</param>
        /// <param name="seesEverything">Whether figures over the whole server are the caller's to see too.</param>
        public CallerProjects(Func<IReadOnlyList<Project>> visible, Func<bool> seesEverything)
        {
            _visible = visible;
            _seesEverything = seesEverything;
        }

        public IReadOnlyList<Project> All => _visible();

        public bool SeesEverything => _seesEverything();

        /// <summary>
        /// The caller's project with this id, name or folder name, in that order; null when there is none, which is also
        /// the answer for another owner's. Names match whole, never in part: 'shop-admin' is not 'shop' (TASK-347).
        /// </summary>
        public Project? Find(string? idOrName)
        {
            if (string.IsNullOrWhiteSpace(idOrName))
                return null;
            var wanted = idOrName.Trim();
            var folder = SpecificationService.SanitizeProjectName(wanted);
            var projects = All;
            return projects.FirstOrDefault(p => p.Id.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                ?? projects.FirstOrDefault(p => p.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                ?? projects.FirstOrDefault(p => folder.Length > 0
                    && (SpecificationService.SanitizeProjectName(p.Name).Equals(folder, StringComparison.OrdinalIgnoreCase)
                        || FolderName(p).Equals(folder, StringComparison.OrdinalIgnoreCase)));
        }

        private static string FolderName(Project project) => Path.GetFileName((project.Paths.Output ?? "").TrimEnd('/', '\\'));
    }
}
