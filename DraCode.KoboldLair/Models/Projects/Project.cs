using DraCode.KoboldLair.Models.Configuration;

namespace DraCode.KoboldLair.Models.Projects
{
    /// <summary>
    /// Represents a project in the KoboldLair system.
    /// Created when Dragon generates a specification, assigned a Wyvern for analysis.
    /// Unified model combining project data and configuration.
    /// </summary>
    public class Project
    {
        /// <summary>
        /// Unique identifier for the project
        /// </summary>
        public string Id { get; set; } = Guid.NewGuid().ToString();

        /// <summary>
        /// Name of the project
        /// </summary>
        public string Name { get; set; } = "";

        /// <summary>
        /// Owner key — the stable `sub` of the caller who created the project (FEATURE-019 D9).
        /// Required on create; references <c>User.Sub</c>.
        /// </summary>
        public string OwnerId { get; set; } = "";

        /// <summary>
        /// Current status of the project
        /// </summary>
        public ProjectStatus Status { get; set; } = ProjectStatus.Prototype;

        /// <summary>
        /// Execution state - controls whether the project is actively being processed
        /// </summary>
        public ProjectExecutionState ExecutionState { get; set; } = ProjectExecutionState.Running;

        /// <summary>
        /// File paths associated with the project
        /// </summary>
        public ProjectPaths Paths { get; set; } = new();

        /// <summary>
        /// Timestamps tracking project lifecycle
        /// </summary>
        public ProjectTimestamps Timestamps { get; set; } = new();

        /// <summary>
        /// Tracking data for project processing
        /// </summary>
        public ProjectTracking Tracking { get; set; } = new();

        /// <summary>
        /// Agent configuration for this project
        /// </summary>
        public AgentsConfig Agents { get; set; } = new();

        /// <summary>
        /// Security settings for the project
        /// </summary>
        public SecurityConfig Security { get; set; } = new();

        /// <summary>
        /// Verification status of the project
        /// </summary>
        public VerificationStatus VerificationStatus { get; set; } = VerificationStatus.NotStarted;

        /// <summary>
        /// Whether the project uses the lifecycle layer (TASK-211, FEATURE-078 D5): the checker agents, the person's
        /// escalation card and fix tasks for repeated failures. A project Dragon creates starts on unless the person said
        /// no; an imported project, and one created before the switch existed, starts off. The question chain ignores it
        /// (D27).
        /// </summary>
        public bool LifecycleEnabled { get; set; }

        /// <summary>
        /// Whether KoboldLair commits the lifecycle files it adds to the project's repository (TASK-213): on for a project it
        /// creates, off for an imported one, whose owner reviews and commits them.
        /// </summary>
        public bool LifecycleCommits { get; set; }

        /// <summary>The project's public preview (TASK-143); null while unpublished.</summary>
        public ProjectPreview? Preview { get; set; }

        /// <summary>
        /// The project's decision-gate overrides (TASK-023): each set knob wins over the server default
        /// (<c>KoboldLair:DecisionGate</c>); null, or a knob left unset, inherits it.
        /// </summary>
        public DecisionGatePolicy? DecisionGate { get; set; }

        /// <summary>
        /// When verification was started
        /// </summary>
        public DateTime? VerificationStartedAt { get; set; }

        /// <summary>
        /// When verification was completed
        /// </summary>
        public DateTime? VerificationCompletedAt { get; set; }

        /// <summary>
        /// Markdown summary of verification results
        /// </summary>
        public string? VerificationReport { get; set; }

        /// <summary>
        /// List of verification checks that were executed
        /// </summary>
        public List<VerificationCheck> VerificationChecks { get; set; } = new();

        /// <summary>
        /// External project references discovered during import (e.g., sibling project dependencies)
        /// </summary>
        public List<ExternalProjectReference> ExternalProjectReferences { get; set; } = new();

        /// <summary>
        /// Additional metadata
        /// </summary>
        public Dictionary<string, string> Metadata { get; set; } = new();
    }

    /// <summary>
    /// Represents an external project reference discovered during import
    /// </summary>
    public class ExternalProjectReference
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public string RelativePath { get; set; } = "";
    }
}
