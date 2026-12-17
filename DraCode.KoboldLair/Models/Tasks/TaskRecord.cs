namespace DraCode.KoboldLair.Models.Tasks
{
    /// <summary>
    /// Represents a tracked task in the orchestrator
    /// </summary>
    public class TaskRecord
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Task { get; set; } = string.Empty;

        /// <summary>
        /// The task's full description as Wyvern wrote it (TASK-268): context, target files, exports and acceptance criteria.
        /// <see cref="Task"/> is only its title line. Null: not looked up yet (a task from before, filled from
        /// <c>analysis.json</c>); empty: none (a rewritten or added task, whose text says what it is).
        /// </summary>
        public string? Description { get; set; }

        /// <summary>
        /// What the task asks, for its Kobold, planner and checks (TASK-268): the title, the description, then any reopen
        /// notes, so a check reading up to the first note still reads the description.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string FullText
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Description))
                    return Task;
                var note = Task.IndexOf(Services.TaskAcceptanceService.ReopenNotePrefix, StringComparison.Ordinal);
                var title = (note >= 0 ? Task[..note] : Task).TrimEnd();
                var notes = note >= 0 ? "\n\n" + Task[note..] : "";
                return title + "\n\n" + Description.Trim() + notes;
            }
        }
        public string AssignedAgent { get; set; } = string.Empty;
        public string? ProjectId { get; set; }
        public TaskStatus Status { get; set; } = TaskStatus.Unassigned;
        public TaskPriority Priority { get; set; } = TaskPriority.Normal;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAt { get; set; }
        public string? ErrorMessage { get; set; }

        /// <summary>
        /// Specification version when this task was created
        /// Used to detect specification drift during execution
        /// </summary>
        public int SpecificationVersion { get; set; } = 1;

        /// <summary>
        /// Content hash of specification when task was created
        /// </summary>
        public string? SpecificationContentHash { get; set; }

        /// <summary>
        /// Task IDs that this task depends on (e.g., ["frontend-1", "frontend-2"])
        /// Stored as structured data to avoid parsing from task description
        /// </summary>
        public List<string> Dependencies { get; set; } = new();
        
        /// <summary>
        /// Git commit SHA created when task was completed (for tracking output files)
        /// </summary>
        public string? CommitSha { get; set; }
        

        /// <summary>
        /// GAP FIX 1: Feature ID this task implements (if any)
        /// Links the task to a specific feature in the specification.
        /// </summary>
        public string? FeatureId { get; set; }

        /// <summary>
        /// List of files created or modified by this task (extracted from git commit)
        /// </summary>
        public List<string> OutputFiles { get; set; } = new();

        // Retry tracking properties
        
        /// <summary>
        /// Number of retry attempts made for this task
        /// </summary>
        public int RetryCount { get; set; } = 0;

        /// <summary>
        /// How often the acceptance check reopened this task (TASK-025, FEATURE-031 D3). Separate from
        /// <see cref="RetryCount"/>, which failure recovery uses for transient errors.
        /// </summary>
        public int AcceptanceAttempts { get; set; } = 0;

        /// <summary>
        /// Every automatic attempt at this task since a person last let it go on (TASK-288, CR-12..CR-14): a rerun after an
        /// incomplete run, an acceptance reopen, a fix round, a plan revision, a refinement. Nothing automatic clears it (a
        /// fix task finishing included); at <c>Verification:MaxAutomaticAttempts</c> the task goes to a person.
        /// </summary>
        public int AutomaticAttempts { get; set; } = 0;

        /// <summary>What each counted attempt was, oldest first (the newest <c>Drake.AttemptHistoryKept</c>): the card lists it.</summary>
        public List<string> AttemptHistory { get; set; } = new();

        /// <summary>
        /// On a fix task (TASK-223, FEATURE-078 D14): the id of the task whose failure it fixes. When the fix is Done the
        /// failed task runs again.
        /// </summary>
        public string? FixesTaskId { get; set; }

        /// <summary>
        /// The agent types that ran this task and escalated it as the wrong type (TASK-258, FEATURE-032 D4), oldest first:
        /// never picked for it again, and two of them send a third such escalation to a person.
        /// </summary>
        public List<string> TriedAgentTypes { get; set; } = new();

        /// <summary>
        /// What the task had spent when it was last reshaped (TASK-027): split or rewritten onto a fresh plan, or handed to
        /// another agent type. Spend-aware reflection counts only what it spends after that; reports still show it all.
        /// </summary>
        public double SpendBaselineUsd { get; set; }

        /// <summary>On a fix task: what failed — <c>failure</c> (recovery gave up) or <c>monitor-&lt;alert&gt;</c> (a repeated alert).</summary>
        public string? FixKind { get; set; }
        
        /// <summary>
        /// Timestamp of the last retry attempt
        /// </summary>
        public DateTime? LastRetryAttempt { get; set; }
        
        /// <summary>
        /// Calculated timestamp when next retry should be attempted
        /// </summary>
        public DateTime? NextRetryAt { get; set; }
        
        /// <summary>
        /// Error category for determining retry eligibility (transient vs permanent)
        /// </summary>
        public string? ErrorCategory { get; set; }
        
        /// <summary>
        /// LLM provider used for this task (for circuit breaker tracking)
        /// </summary>
        public string? Provider { get; set; }

        /// <summary>
        /// Warning flag set when task completed but git commit failed.
        /// Code output exists in workspace but was never committed to the repository.
        /// </summary>
        public bool CommitFailed { get; set; }

        /// <summary>
        /// What the task left for the tasks that depend on it, written when it was done (TASK-274): its interface, choices,
        /// what is unfinished or fragile, what not to redo. Null: none was written.
        /// </summary>
        public string? HandoffNote { get; set; }
    }
}
