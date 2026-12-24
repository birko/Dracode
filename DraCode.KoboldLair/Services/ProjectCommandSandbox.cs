using Birko.AI.Tools;
using Birko.Helpers;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// How a project's commands run (TASK-245): a Kobold's <c>run_command</c> and the project's verification steps alike.
    /// <list type="bullet">
    /// <item><b>Every OS.</b> A clean environment with no server secrets, and HOME, TEMP and caches in the project's
    /// <c>.sandbox</c> folder (<see cref="CommandEnvironment"/>).</item>
    /// <item><b>Linux, where bubblewrap runs.</b> The command sees only the project's folder (and an imported project's
    /// source) read-write, the granted paths in <c>relaxed</c> mode, and the system folders read-only; the network is off
    /// in <c>strict</c> mode (TASK-246).</item>
    /// <item><b>Elsewhere.</b> The clean environment only, unless <c>KoboldLair:Security:RequireCommandSandbox</c> is on;
    /// then the command is refused.</item>
    /// </list>
    /// </summary>
    public sealed class ProjectCommandSandbox : ICommandSandbox
    {
        private readonly string _home;
        private readonly IReadOnlyList<string> _writable;
        private readonly bool _allowNetwork;
        private readonly bool _requireBoundary;
        private readonly Func<bool> _bubblewrapAvailable;

        /// <param name="projectFolder">KoboldLair's folder for the project (its <c>Paths.Output</c>): the workspace, the
        /// worktrees and the sandbox folder live in it.</param>
        /// <param name="extraWritable">Also writable: an imported project's source folder, the granted paths in relaxed mode.</param>
        /// <param name="bubblewrapAvailable">Whether bubblewrap runs here; <see cref="BubblewrapSandbox.IsAvailable"/> when null.</param>
        /// <param name="home">Where HOME, TEMP and the caches go; <c>.sandbox</c> in the project's folder when null.</param>
        public ProjectCommandSandbox(string projectFolder, IEnumerable<string> extraWritable, bool allowNetwork,
            bool requireBoundary, Func<bool>? bubblewrapAvailable = null, string? home = null)
        {
            projectFolder = Path.GetFullPath(projectFolder);
            _home = home != null ? Path.GetFullPath(home) : Path.Combine(projectFolder, ".sandbox");
            _writable = new[] { projectFolder }.Concat(extraWritable.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Path.GetFullPath))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _allowNetwork = allowNetwork;
            _requireBoundary = requireBoundary;
            _bubblewrapAvailable = bubblewrapAvailable ?? BubblewrapSandbox.IsAvailable;
        }

        /// <summary>The sandbox for <paramref name="project"/>'s commands, from its folder, source path, mode and grants.</summary>
        public static ProjectCommandSandbox For(Project project, bool requireBoundary, Func<bool>? bubblewrapAvailable = null)
        {
            var mode = project.Security.SandboxMode;
            var extra = new List<string>();
            if (project.Metadata.TryGetValue("IsExistingProject", out var existing) && existing == "true"
                && project.Metadata.TryGetValue("SourcePath", out var source) && !string.IsNullOrWhiteSpace(source))
                extra.Add(source);
            if (SandboxModes.GrantsExternalPaths(mode))
                extra.AddRange(project.Security.AllowedExternalPaths);
            return new ProjectCommandSandbox(project.Paths.Output, extra, SandboxModes.AllowsNetwork(mode), requireBoundary,
                bubblewrapAvailable);
        }

        /// <summary>
        /// The sandbox for an ad-hoc run (TASK-350): only its <paramref name="worktree"/> is writable, with the network, as a
        /// project's in <c>workspace</c> mode. HOME and the caches are in <c>.koboldlair/.sandbox</c> of the caller's folder,
        /// shared by its runs: beside the worktree, so a run's commit never takes them, and ignored by git for the caller's.
        /// </summary>
        public static ProjectCommandSandbox ForAdHoc(string cwd, string worktree, bool requireBoundary, Func<bool>? bubblewrapAvailable = null)
        {
            var home = Path.Combine(cwd, ".koboldlair", ".sandbox");
            Directory.CreateDirectory(home);
            File.WriteAllText(Path.Combine(home, ".gitignore"), "*\n");
            return new ProjectCommandSandbox(worktree, [home], allowNetwork: true, requireBoundary, bubblewrapAvailable, home);
        }

        /// <summary>The folders a command may write: the project's folder first.</summary>
        public IReadOnlyList<string> WritablePaths => _writable;

        public ProcessRunRequest Prepare(ProcessRunRequest request)
        {
            var clean = request with
            {
                InheritEnvironment = false,
                Environment = CommandEnvironment.For(_home),
            };

            if (_bubblewrapAvailable())
                return new BubblewrapSandbox(new BubblewrapOptions { WritablePaths = _writable, AllowNetwork = _allowNetwork })
                    .Prepare(clean);

            if (_requireBoundary)
                throw new InvalidOperationException(
                    "Commands cannot be sandboxed on this server (bubblewrap is not available), and " +
                    "KoboldLair:Security:RequireCommandSandbox is on, so the command was not run.");
            return clean;
        }
    }
}
