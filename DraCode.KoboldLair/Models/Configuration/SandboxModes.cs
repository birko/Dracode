namespace DraCode.KoboldLair.Models.Configuration
{
    /// <summary>
    /// A project's sandbox mode (TASK-246, enforced with TASK-245), for the file tools and <c>run_command</c> alike:
    /// <list type="bullet">
    /// <item><c>workspace</c> (the default): the project's own folders only, network on;</item>
    /// <item><c>relaxed</c>: those and the granted external paths, network on;</item>
    /// <item><c>strict</c>: the project's own folders only, no network for commands.</item>
    /// </list>
    /// </summary>
    public static class SandboxModes
    {
        public const string Workspace = "workspace";
        public const string Relaxed = "relaxed";
        public const string Strict = "strict";

        /// <summary>A stored mode as one of the three; anything unknown reads as the default.</summary>
        public static string Normalize(string? mode) => mode?.Trim().ToLowerInvariant() switch
        {
            Relaxed => Relaxed,
            Strict => Strict,
            _ => Workspace
        };

        /// <summary>Whether the granted external paths are open to the project's agents.</summary>
        public static bool GrantsExternalPaths(string? mode) => Normalize(mode) == Relaxed;

        /// <summary>Whether the project's commands may use the network.</summary>
        public static bool AllowsNetwork(string? mode) => Normalize(mode) != Strict;

        /// <summary>
        /// A path was granted to a project in <c>workspace</c> mode, which grants none: it moves to <c>relaxed</c> so the
        /// grant means something. Returns whether the mode changed.
        /// </summary>
        public static bool RelaxForGrantedPaths(SecurityConfig security)
        {
            if (security.AllowedExternalPaths.Count == 0 || Normalize(security.SandboxMode) != Workspace)
                return false;
            security.SandboxMode = Relaxed;
            return true;
        }
    }
}
