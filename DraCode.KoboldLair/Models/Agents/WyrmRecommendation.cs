namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>
    /// Represents Wyrm's pre-analysis recommendations for a project.
    /// Used to guide Wyvern's analysis with suggested agent types.
    /// </summary>
    public class WyrmRecommendation
    {
        /// <summary>
        /// Project ID this recommendation is for
        /// </summary>
        public string ProjectId { get; set; } = "";

        /// <summary>
        /// Project name
        /// </summary>
        public string ProjectName { get; set; } = "";

        /// <summary>
        /// When the recommendation was created
        /// </summary>
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Wyrm's overall analysis summary
        /// </summary>
        public string AnalysisSummary { get; set; } = "";

        /// <summary>
        /// Recommended primary programming language(s)
        /// </summary>
        public List<string> RecommendedLanguages { get; set; } = new();

        /// <summary>
        /// Recommended specialized agents for different task areas.
        /// Key: Area name (e.g., "backend", "frontend", "database")
        /// Value: Agent type (e.g., "csharp", "typescript", "documentation")
        /// </summary>
        public Dictionary<string, string> RecommendedAgentTypes { get; set; } = new();

        /// <summary>
        /// Detected technical stack components
        /// </summary>
        public List<string> TechnicalStack { get; set; } = new();

        /// <summary>
        /// Suggested task breakdown areas
        /// </summary>
        public List<string> SuggestedAreas { get; set; } = new();

        /// <summary>
        /// Estimated complexity (Low, Medium, High)
        /// </summary>
        public string Complexity { get; set; } = "Medium";

        /// <summary>
        /// Explicit constraints from the specification (e.g., "no frameworks", "vanilla only")
        /// Used to prevent downstream agents from violating spec requirements
        /// </summary>
        public List<string> Constraints { get; set; } = new();

        /// <summary>
        /// Features explicitly marked as out of scope in the specification
        /// Downstream agents must NOT implement these
        /// </summary>
        public List<string> OutOfScope { get; set; } = new();

        /// <summary>
        /// Recommended verification steps for project validation
        /// </summary>
        public List<VerificationStepDefinition> VerificationSteps { get; set; } = new();

        /// <summary>
        /// Additional notes from Wyrm's analysis
        /// </summary>
        public string Notes { get; set; } = "";

        /// <summary>
        /// The project's lasting records as this analysis sees them (TASK-215, FEATURE-078 D7): conventions, vocabulary and
        /// hard-to-reverse choices, each quoting its specification line. Asked for only on a project with the lifecycle
        /// layer; merged into <c>project-conventions.json</c> (<see cref="Services.ProjectConventions"/>), not kept here.
        /// </summary>
        public List<ProjectRecordDraft>? Records { get; set; }

        /// <summary>Earlier records the specification no longer supports, each with the reason (TASK-215).</summary>
        public List<RetiredRecord>? RetiredRecords { get; set; }
    }

    /// <summary>One record as Wyrm returns it: an earlier record's id, or none for a new one.</summary>
    public class ProjectRecordDraft
    {
        public string? Id { get; set; }

        /// <summary><c>convention</c>, <c>term</c> or <c>decision</c>.</summary>
        public string Kind { get; set; } = "";

        public string Text { get; set; } = "";

        /// <summary>The specification line it came from, quoted.</summary>
        public string Source { get; set; } = "";
    }

    /// <summary>An earlier record Wyrm retires, and why.</summary>
    public class RetiredRecord
    {
        public string Id { get; set; } = "";
        public string Reason { get; set; } = "";
    }
}
