using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using Birko.AI.Orchestration.Models;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>
    /// The first prompt of a Kobold's run (TASK-311, CR-43): the execution rules, the integration protocol, the file
    /// placement rules, the workspace state, insights from similar tasks, the module APIs, the specification, the plan
    /// and the task. Text only: it reads the Kobold's assignment and changes nothing; its size budget is
    /// <see cref="FirstPromptBudget"/>'s (TASK-296). Moved out of <see cref="Kobold"/>, which holds the run paths.
    /// </summary>
    internal sealed class KoboldPromptBuilder
    {
        private readonly Kobold _kobold;

        internal KoboldPromptBuilder(Kobold kobold) => _kobold = kobold;

        // What the prompt reads from the Kobold's assignment
        private KoboldImplementationPlan? ImplementationPlan => _kobold.ImplementationPlan;
        private string AgentType => _kobold.AgentType;
        private string? TaskDescription => _kobold.TaskDescription;
        private string? SpecificationContext => _kobold.SpecificationContext;
        private string? ProjectId => _kobold.ProjectId;
        private ProjectStructure? ProjectStructure => _kobold.ProjectStructure;
        private Dictionary<string, List<string>>? ModuleApis => _kobold.ModuleApis;
        private Guid Id => _kobold.Id;
        private Guid? TaskId => _kobold.TaskId;
        private Birko.AI.Agents.Agent Agent => _kobold.Agent;
        private bool IsParallelMode() => _kobold.IsParallelMode();
        private List<ImplementationStep> FilterAssignedSteps(List<ImplementationStep> steps) => _kobold.FilterAssignedSteps(steps);

        /// <summary>
        /// Builds the full task prompt including plan context if available.
        /// Phase 3: Supports progressive detail reveal to reduce token usage.
        /// Phase 4: Filters steps based on assigned step indices for parallel execution.
        /// </summary>
        /// <param name="useProgressiveReveal">Whether to use progressive detail reveal (default: true)</param>
        /// <param name="mediumDetailCount">Number of upcoming steps to show medium details for (default: 2)</param>
        /// <param name="sharedPlanningContext">Optional shared planning context for workspace awareness</param>
        internal async Task<string> BuildAsync(
            bool useProgressiveReveal = true,
            int mediumDetailCount = 2,
            SharedPlanningContextService? sharedPlanningContext = null)
        {
            var sb = new System.Text.StringBuilder();

            // Phase 4: Filter steps based on assigned step indices
            var stepsToDisplay = FilterAssignedSteps(ImplementationPlan?.Steps ?? new List<ImplementationStep>());

            sb.AppendLine("# Task Context");
            sb.AppendLine();
            sb.AppendLine("You are working on a task that is part of a larger project.");
            sb.AppendLine();

            // Add mandatory execution rules
            AppendExecutionRules(sb, AgentType);

            // Add integration task protocol if this task has many dependencies
            AppendIntegrationProtocol(sb);

            // Add file location guidelines - CRITICAL for correct file placement
            AppendFileLocationGuidelines(sb, ProjectStructure, AgentType);

            // Add workspace state section - CRITICAL for execution context
            await AppendWorkspaceStateAsync(sb, sharedPlanningContext);

            // Add execution insights from similar tasks - helps avoid repeating mistakes
            await AppendExecutionInsightsAsync(sb, sharedPlanningContext);

            // Gap 4 fix: Include module API signatures so executing Kobold can verify imports
            if (ModuleApis != null && ModuleApis.Count > 0)
            {
                sb.AppendLine("## Module APIs (for import verification)");
                sb.AppendLine();
                sb.AppendLine("These are the PUBLIC APIs of existing modules. When importing or using these modules,");
                sb.AppendLine("you MUST use their ACTUAL signatures below. Do NOT assume or guess function signatures.");
                sb.AppendLine();

                foreach (var module in ModuleApis.OrderBy(m => m.Key))
                {
                    sb.AppendLine($"### `{module.Key}`");
                    sb.AppendLine("```");
                    foreach (var sig in module.Value)
                    {
                        sb.AppendLine(sig);
                    }
                    sb.AppendLine("```");
                    sb.AppendLine();
                }

                sb.AppendLine("---");
                sb.AppendLine();
            }

            // Add specification context if available
            if (!string.IsNullOrEmpty(SpecificationContext))
            {
                sb.AppendLine("## Project Specification");
                sb.AppendLine();
                sb.AppendLine(FirstPromptBudget.Specification(SpecificationContext, _kobold.AssignedSpecificationText));
                sb.AppendLine();
                sb.AppendLine("---");
                sb.AppendLine();
            }

            // Add plan context if available
            if (ImplementationPlan != null && ImplementationPlan.Steps.Count > 0)
            {
                AppendPlan(sb, stepsToDisplay, useProgressiveReveal, mediumDetailCount);
            }

            // Add task description
            sb.AppendLine("## Your Task");
            sb.AppendLine();
            sb.AppendLine(TaskDescription ?? "");
            sb.AppendLine();

            if (ImplementationPlan == null && !string.IsNullOrEmpty(SpecificationContext))
            {
                sb.AppendLine("**Important**: Keep the project specification in mind while completing this task. Ensure your implementation aligns with the overall project requirements and architecture described above.");
            }

            return sb.ToString();
        }

        /// <summary>
        /// How a plan is worked, said once for a run of the whole plan and a parallel batch alike (TASK-306): each step
        /// marked with <c>update_plan_step</c> when done, failed or skipped, and <c>reflect</c> every third turn. The
        /// tools document their own arguments. There is no "ERROR ANALYSIS" block to write: nothing read it, and it
        /// cost output tokens on every error.
        /// </summary>
        internal static readonly string[] PlanProtocol =
        [
            "## Working the Plan",
            "",
            "- When a step is done, call `update_plan_step` with status \"completed\" at once: it saves your progress, so the task can resume if it is interrupted. First check that the step's files exist and hold what the step asked for.",
            "- A step that fails: status \"failed\", saying why. A step that should not run: status \"skipped\", saying why.",
            "- After a failure, find out why before trying again, and change what you do: the same attempt fails the same way.",
            "- Call `reflect` every 3 iterations; it can escalate when you are stuck.",
        ];

        /// <summary>
        /// The plan section, one builder for both modes (TASK-306): the header says which steps are this run's, then
        /// <see cref="PlanProtocol"/>, the step list and the step details.
        /// </summary>
        private void AppendPlan(System.Text.StringBuilder sb, List<ImplementationStep> stepsToDisplay,
            bool useProgressiveReveal, int mediumDetailCount)
        {
            var plan = ImplementationPlan!;
            var parallel = IsParallelMode();

            sb.AppendLine("## Implementation Plan");
            sb.AppendLine();
            if (parallel)
            {
                sb.AppendLine($"You are executing {stepsToDisplay.Count} of the plan's {plan.Steps.Count} steps; other Kobolds work on the rest at the same time.");
                sb.AppendLine("Work only on your steps, in order, and do not change files outside them.");
            }
            else
            {
                sb.AppendLine("Execute each step in order.");
            }
            sb.AppendLine();
            foreach (var line in PlanProtocol)
            {
                sb.AppendLine(line);
            }
            sb.AppendLine();

            foreach (var step in stepsToDisplay)
            {
                sb.AppendLine($"{StatusIcon(step.Status)} Step {step.Index}: {step.Title}");
            }
            sb.AppendLine();

            if (parallel)
            {
                var open = stepsToDisplay.Where(s => s.Status == StepStatus.Pending || s.Status == StepStatus.InProgress).ToList();
                if (open.Count > 0)
                {
                    sb.AppendLine("### Step Details");
                    sb.AppendLine();
                    AppendStepDetail(sb, $"**START WITH: Step {open[0].Index}: {open[0].Title}** ⭐", open[0], withFiles: true);
                    foreach (var step in open.Skip(1))
                    {
                        AppendStepDetail(sb, $"**Then Step {step.Index}: {step.Title}**", step, withFiles: false);
                    }
                }
            }
            else
            {
                if (plan.CurrentStepIndex > 0)
                {
                    sb.AppendLine($"**Resume from Step {plan.CurrentStepIndex + 1}**");
                    sb.AppendLine();
                }

                if (useProgressiveReveal && plan.Steps.Count > 3)
                {
                    sb.AppendLine("### Step Details (Progressive)");
                    sb.AppendLine();

                    var currentIndex = plan.CurrentStepIndex;
                    if (currentIndex < plan.Steps.Count)
                    {
                        var current = plan.Steps[currentIndex];
                        AppendStepDetail(sb, $"**CURRENT STEP {current.Index}: {current.Title}** ⭐", current, withFiles: true);
                    }

                    for (int i = currentIndex + 1; i < Math.Min(currentIndex + 1 + mediumDetailCount, plan.Steps.Count); i++)
                    {
                        var step = plan.Steps[i];
                        AppendStepDetail(sb, $"**Upcoming Step {step.Index}: {step.Title}**", step, withFiles: false);
                    }

                    if (currentIndex + 1 + mediumDetailCount < plan.Steps.Count)
                    {
                        sb.AppendLine("**Later Steps (Summary):**");
                        for (int i = currentIndex + 1 + mediumDetailCount; i < plan.Steps.Count; i++)
                        {
                            var step = plan.Steps[i];
                            sb.AppendLine($"{StatusIcon(step.Status)} Step {step.Index}: {step.Title}");
                        }
                        sb.AppendLine();
                    }
                }
                else
                {
                    sb.AppendLine("### Step Details");
                    sb.AppendLine();
                    foreach (var step in plan.Steps.Where(s => s.Status == StepStatus.Pending || s.Status == StepStatus.InProgress))
                    {
                        AppendStepDetail(sb, $"**Step {step.Index}: {step.Title}**", step, withFiles: true);
                    }
                }
            }

            sb.AppendLine("---");
            sb.AppendLine();
        }

        private static string StatusIcon(StepStatus status) => status switch
        {
            StepStatus.Completed => "[x]",
            StepStatus.InProgress => "[>]",
            StepStatus.Failed => "[!]",
            StepStatus.Skipped => "[-]",
            _ => "[ ]"
        };

        private static void AppendStepDetail(System.Text.StringBuilder sb, string heading, ImplementationStep step, bool withFiles)
        {
            sb.AppendLine(heading);
            sb.AppendLine();
            sb.AppendLine(step.Description);
            sb.AppendLine();
            if (!withFiles) return;
            AppendFiles(sb, "Files to create:", step.FilesToCreate);
            AppendFiles(sb, "Files to modify:", step.FilesToModify);
        }

        private static void AppendFiles(System.Text.StringBuilder sb, string label, List<string> files)
        {
            if (files.Count == 0) return;
            sb.AppendLine(label);
            foreach (var file in files)
            {
                sb.AppendLine($"- {file}");
            }
            sb.AppendLine();
        }


        /// <summary>
        /// Appends workspace state information to the prompt
        /// </summary>
        private async Task AppendWorkspaceStateAsync(System.Text.StringBuilder sb, SharedPlanningContextService? sharedPlanningContext)
        {
            sb.AppendLine("## Workspace State");
            sb.AppendLine();

            try
            {
                var workspacePath = Agent.Options.WorkingDirectory;
                if (!Directory.Exists(workspacePath))
                {
                    sb.AppendLine("Workspace directory does not exist yet. You will be creating it.");
                    sb.AppendLine();
                    sb.AppendLine("---");
                    sb.AppendLine();
                    return;
                }

                // Existing files, never inside .git, node_modules, bin, obj or .vs at any depth (TASK-296)
                var files = FirstPromptBudget.ListWorkspace(workspacePath);

                if (!files.Any())
                {
                    sb.AppendLine("The workspace is currently empty.");
                    sb.AppendLine();
                }
                else
                {
                    // Get files in use by other agents
                    HashSet<string>? filesInUse = null;
                    Dictionary<string, FileMetadata>? fileMetadata = null;
                    
                    if (sharedPlanningContext != null && !string.IsNullOrEmpty(ProjectId))
                    {
                        filesInUse = await sharedPlanningContext.GetFilesInUseAsync(ProjectId);
                        fileMetadata = await sharedPlanningContext.GetFileMetadataAsync(ProjectId);
                    }

                    sb.AppendLine("**Existing files in workspace:**");
                    sb.AppendLine();

                    // Categorize by type; a list over its budget names the first files and says how many it left out
                    var filesByCategory = files.Take(FirstPromptBudget.WorkspaceFiles)
                        .GroupBy(f => GetFileCategoryForDisplay(f))
                        .OrderBy(g => g.Key);

                    foreach (var category in filesByCategory)
                    {
                        sb.AppendLine($"**{category.Key}:**");
                        foreach (var file in category.OrderBy(f => f))
                        {
                            var inUseMarker = filesInUse != null && filesInUse.Contains(file) ? " 🔒 (being modified by another agent)" : "";
                            
                            // Add file purpose if available
                            var purpose = "";
                            if (fileMetadata != null && fileMetadata.TryGetValue(file, out var meta))
                            {
                                if (!string.IsNullOrWhiteSpace(meta.Purpose))
                                {
                                    var purposeText = meta.Purpose.Length > 100 
                                        ? meta.Purpose.Substring(0, 100) + "..." 
                                        : meta.Purpose;
                                    purpose = $"\n  Purpose: {purposeText}";
                                }
                            }
                            
                            sb.AppendLine($"- {file}{inUseMarker}{purpose}");
                        }
                        sb.AppendLine();
                    }
                    if (files.Count > FirstPromptBudget.WorkspaceFiles)
                    {
                        sb.AppendLine(FirstPromptBudget.MoreFiles(files.Count - FirstPromptBudget.WorkspaceFiles));
                        sb.AppendLine();
                    }

                    sb.AppendLine("**CRITICAL FILE RULES**: ");
                    sb.AppendLine("- Files listed above ALREADY EXIST - you MUST use `read_file` first, then `edit_file` to modify them");
                    sb.AppendLine("- **NEVER use `edit_file` without reading the file first** - you must see the actual content to provide the correct `old_text`");
                    sb.AppendLine("- **NEVER guess what's in a file** - always `read_file` to see the real content before editing");
                    sb.AppendLine("- Files marked 🔒 are currently being worked on - avoid modifying them to prevent conflicts");
                    sb.AppendLine("- Check the plan's `filesToCreate` vs `filesToModify` to know which operation to use");
                    sb.AppendLine("- Consider each file's purpose when deciding how to modify it");
                    sb.AppendLine("- Before using `write_file`, verify the file doesn't exist above");
                    sb.AppendLine();
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"⚠️ Could not read workspace state: {ex.Message}");
                sb.AppendLine("Proceed with caution - use list_files tool to check before creating files.");
                sb.AppendLine();
                _kobold.Logger?.LogWarning(ex, "Failed to build workspace state for Kobold {KoboldId}", Id.ToString()[..8]);
            }

            sb.AppendLine("---");
            sb.AppendLine();
        }

        /// <summary>
        /// Appends execution insights from similar tasks to help avoid repeating mistakes
        /// and benefit from past successes
        /// </summary>
        private async Task AppendExecutionInsightsAsync(
            System.Text.StringBuilder sb,
            SharedPlanningContextService? sharedPlanningContext)
        {
            if (sharedPlanningContext == null || string.IsNullOrEmpty(ProjectId))
            {
                return;
            }

            try
            {
                var hasAnyInsights = false;
                var insights = new System.Text.StringBuilder();

                // Get similar task insights from this project
                var similarTasks = await sharedPlanningContext.GetSimilarTaskInsightsAsync(
                    ProjectId, AgentType, maxResults: 5);

                if (similarTasks.Any())
                {
                    hasAnyInsights = true;
                    insights.AppendLine("### Similar Tasks in This Project");
                    insights.AppendLine();
                    insights.AppendLine("Recent tasks of your type completed successfully:");
                    insights.AppendLine();

                    foreach (var task in similarTasks.Take(3))
                    {
                        var duration = task.DurationSeconds < 60
                            ? $"{task.DurationSeconds:F0}s"
                            : $"{task.DurationSeconds / 60:F1}m";
                        insights.AppendLine($"- Completed in {duration} ({task.CompletedSteps}/{task.StepCount} steps, {task.TotalIterations} iterations)");

                        // CONTEXT SLIPPING FIX: Include lessons learned from similar tasks
                        if (task.ResolvedIssues.Any())
                        {
                            insights.AppendLine("  - Issues resolved:");
                            foreach (var issue in task.ResolvedIssues.Take(2))
                            {
                                var issueSummary = issue.Length > 80 ? issue.Substring(0, 80) + "..." : issue;
                                insights.AppendLine($"    • {issueSummary}");
                            }
                        }

                        if (task.SuccessfulPatterns.Any())
                        {
                            insights.AppendLine("  - What worked:");
                            foreach (var pattern in task.SuccessfulPatterns.Take(2))
                            {
                                var patternSummary = pattern.Length > 80 ? pattern.Substring(0, 80) + "..." : pattern;
                                insights.AppendLine($"    • {patternSummary}");
                            }
                        }
                    }
                    insights.AppendLine();
                }

                // Get cross-project insights
                var crossProjectInsights = await sharedPlanningContext.GetCrossProjectInsightsAsync(
                    ProjectId, AgentType, maxResults: 3);

                if (crossProjectInsights.Any())
                {
                    hasAnyInsights = true;
                    insights.AppendLine("### Cross-Project Patterns");
                    insights.AppendLine();
                    insights.AppendLine("Approaches that worked in similar projects:");
                    insights.AppendLine();

                    var avgSteps = crossProjectInsights.Any() ? crossProjectInsights.Average(i => i.StepCount) : 0;
                    var avgIterations = crossProjectInsights.Any() ? crossProjectInsights.Average(i => i.TotalIterations) : 0;

                    insights.AppendLine($"- Typical complexity: {avgSteps:F1} steps, {avgIterations:F0} iterations");

                    if (crossProjectInsights.Any(i => i.DurationSeconds < 30))
                    {
                        insights.AppendLine("- Quick tasks are often solvable in under 30 seconds");
                    }

                    insights.AppendLine();
                }

                // Get best practices for this agent type
                var bestPractices = await sharedPlanningContext.GetBestPracticesAsync(AgentType);
                if (bestPractices.Any())
                {
                    hasAnyInsights = true;
                    insights.AppendLine("### Best Practices for Your Agent Type");
                    insights.AppendLine();

                    foreach (var practice in bestPractices)
                    {
                        insights.AppendLine($"- **{practice.Key}**: {practice.Value}");
                    }
                    insights.AppendLine();
                }

                // Get related plans that worked on similar files
                if (ImplementationPlan != null && TaskId.HasValue)
                {
                    var relatedFiles = new List<string>();
                    foreach (var step in ImplementationPlan.Steps)
                    {
                        relatedFiles.AddRange(step.FilesToCreate);
                        relatedFiles.AddRange(step.FilesToModify);
                    }

                    if (relatedFiles.Any())
                    {
                        var relatedPlans = await sharedPlanningContext.GetRelatedPlansAsync(
                            ProjectId ?? "", TaskId.Value.ToString(), relatedFiles);

                        if (relatedPlans.Any())
                        {
                            hasAnyInsights = true;
                            insights.AppendLine("### Related Completed Tasks");
                            insights.AppendLine();
                            insights.AppendLine("These tasks worked on similar files. Review their approaches:");

                            foreach (var plan in relatedPlans.Take(3))
                            {
                                var taskDesc = plan.TaskDescription.Length > 50
                                    ? plan.TaskDescription.Substring(0, 50) + "..."
                                    : plan.TaskDescription;

                                insights.AppendLine($"- **{taskDesc}**");
                                insights.AppendLine($"  - Status: {plan.Status}");
                                insights.AppendLine($"  - Steps: {plan.CompletedStepsCount}/{plan.Steps.Count} completed");

                                // Show shared files
                                var sharedFiles = new HashSet<string>();
                                foreach (var step in plan.Steps)
                                {
                                    foreach (var file in step.FilesToCreate.Concat(step.FilesToModify))
                                    {
                                        if (relatedFiles.Contains(file))
                                        {
                                            sharedFiles.Add(file);
                                        }
                                    }
                                }

                                if (sharedFiles.Any())
                                {
                                    insights.AppendLine($"  - Shared files: {string.Join(", ", sharedFiles.Take(3))}{(sharedFiles.Count > 3 ? "..." : "")}");
                                }

                                insights.AppendLine();
                            }
                        }
                    }
                }

                // Only add the section if we have insights
                if (hasAnyInsights)
                {
                    sb.AppendLine("## Execution Insights");
                    sb.AppendLine();
                    sb.AppendLine("This section shows patterns from similar completed tasks. Use this information to:");
                    sb.AppendLine("- Avoid approaches that have failed before");
                    sb.AppendLine("- Follow patterns that have worked well");
                    sb.AppendLine("- Estimate task complexity realistically");
                    sb.AppendLine();
                    sb.AppendLine(insights.ToString());
                    sb.AppendLine("---");
                    sb.AppendLine();
                }
            }
            catch (Exception ex)
            {
                // Don't fail the prompt build if insights can't be loaded
                _kobold.Logger?.LogDebug(ex, "Could not load execution insights for Kobold {KoboldId}", Id.ToString()[..8]);
            }
        }

        /// <summary>
        /// Appends mandatory execution rules: read-before-write, no duplicates, correct imports. The import-extension line
        /// is JavaScript's, so only a web agent type gets it (TASK-330, <see cref="WebStack.IsWebAgentType"/>).
        /// </summary>
        internal static void AppendExecutionRules(System.Text.StringBuilder sb, string agentType)
        {
            sb.AppendLine("## MANDATORY EXECUTION RULES");
            sb.AppendLine();
            sb.AppendLine("### 1. Read Before Write (MANDATORY)");
            sb.AppendLine("Before EVERY file modification:");
            sb.AppendLine("- Use `read_file` to get the CURRENT contents of the file");
            sb.AppendLine("- Check what already exists — other tasks may have modified it since your plan was created");
            sb.AppendLine("- NEVER write a file based on what you THINK it contains — always read first");
            sb.AppendLine();
            sb.AppendLine("### 2. No Duplicate Declarations (MANDATORY)");
            sb.AppendLine("When modifying shared files (types, configs, entry points):");
            sb.AppendLine("- If an interface, class, function, or type ALREADY EXISTS in the file, do NOT declare a second copy");
            sb.AppendLine("- Instead: EXTEND or UPDATE the existing declaration");
            sb.AppendLine();
            sb.AppendLine("### 3. Import Consistency (MANDATORY)");
            sb.AppendLine("- When importing from other modules, use the ACTUAL exported names (read the target file if unsure)");
            sb.AppendLine("- Match function signatures exactly: correct parameter count, types, and return types");
            if (WebStack.IsWebAgentType(agentType))
                sb.AppendLine("- Use consistent import extensions throughout the project (all `.js` or all `.ts`, not mixed)");
            sb.AppendLine();
            sb.AppendLine("### 4. No Spec Violations");
            sb.AppendLine("- Do NOT add runtime dependencies unless the spec explicitly allows them");
            sb.AppendLine("- Do NOT implement features marked as out-of-scope or future work");
            sb.AppendLine("- Do NOT add frameworks/libraries the spec forbids");
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
        }

        /// <summary>
        /// Appends integration task protocol when this task has many dependencies.
        /// Forces the Kobold to read all dependency files before writing any code.
        /// </summary>
        private void AppendIntegrationProtocol(System.Text.StringBuilder sb)
        {
            // Count dependencies from the task description
            var dependencyCount = 0;
            if (ImplementationPlan?.Steps != null)
            {
                var allFilesToModify = ImplementationPlan.Steps
                    .SelectMany(s => s.FilesToModify)
                    .Distinct()
                    .Count();
                var allImports = ImplementationPlan.Steps
                    .SelectMany(s => s.FilesToCreate.Concat(s.FilesToModify))
                    .Distinct()
                    .Count();
                dependencyCount = Math.Max(allFilesToModify, allImports);
            }

            // Also check task description for dependency markers
            if (TaskDescription != null)
            {
                var depMatches = System.Text.RegularExpressions.Regex.Matches(TaskDescription, @"depends on:\s*([^)]+)\)");
                foreach (System.Text.RegularExpressions.Match match in depMatches)
                {
                    dependencyCount = Math.Max(dependencyCount, match.Groups[1].Value.Split(',').Length);
                }
            }

            if (dependencyCount >= 4)
            {
                sb.AppendLine("## ⚡ INTEGRATION TASK PROTOCOL");
                sb.AppendLine();
                sb.AppendLine("This task integrates MULTIPLE modules. Before writing ANY code:");
                sb.AppendLine("1. **Read EVERY file** you will import from — use `read_file` on each dependency module");
                sb.AppendLine("2. **Note the EXACT** function signatures, constructor parameters, exported types, and interface shapes");
                sb.AppendLine("3. **Only then** start implementing, using the ACTUAL APIs you discovered");
                sb.AppendLine();
                sb.AppendLine("Do NOT assume what a module exports — READ IT FIRST. API assumptions are the #1 cause of integration bugs.");
                sb.AppendLine();
                sb.AppendLine("---");
                sb.AppendLine();
            }
        }

        /// <summary>
        /// Appends file location guidelines to ensure files are created in correct directories. A web project's rules
        /// are given only to a web agent type (TASK-305): a C# or Python task was told where its .js and .css files go.
        /// </summary>
        internal static void AppendFileLocationGuidelines(System.Text.StringBuilder sb, ProjectStructure? structure, string agentType)
        {
            var web = WebStack.IsWebAgentType(agentType);
            sb.AppendLine("## File Location Guidelines");
            sb.AppendLine();

            // Use project-specific structure if available
            var hasProjectGuidelines = structure != null &&
                (structure.DirectoryPurposes.Any() || structure.FileLocationGuidelines.Any());

            if (hasProjectGuidelines && structure != null)
            {
                if (structure.NamingConventions.Any())
                {
                    sb.AppendLine("**Naming Conventions:**");
                    foreach (var convention in structure.NamingConventions)
                    {
                        sb.AppendLine($"- {convention.Key}: {convention.Value}");
                    }
                    sb.AppendLine();
                }

                if (structure.DirectoryPurposes.Any())
                {
                    sb.AppendLine("**Directory Organization:**");
                    foreach (var dir in structure.DirectoryPurposes)
                    {
                        sb.AppendLine($"- `{dir.Key}`: {dir.Value}");
                    }
                    sb.AppendLine();
                }

                if (structure.FileLocationGuidelines.Any())
                {
                    sb.AppendLine("**File Placement Rules (MUST FOLLOW):**");
                    foreach (var guideline in structure.FileLocationGuidelines)
                    {
                        sb.AppendLine($"- {guideline.Key} files → `{guideline.Value}`");
                    }
                    sb.AppendLine();
                }
            }
            else
            {
                // Default file location guidelines when no project-specific structure is provided
                sb.AppendLine("**Default File Placement Rules (MUST FOLLOW):**");
                sb.AppendLine();
                if (web)
                {
                    sb.AppendLine("**Web Project (HTML/JS/CSS):**");
                    foreach (var rule in WebStack.FileRules) sb.AppendLine($"- {rule}");
                }
                else
                {
                    sb.AppendLine("- Source code → `src/` folder");
                    sb.AppendLine("- Tests → `tests/` folder");
                    sb.AppendLine("- Configuration → `config/` folder");
                }
                sb.AppendLine();
            }

            if (web && hasProjectGuidelines)
            {
                sb.AppendLine("**CRITICAL**: `.js`, `.ts`, and `.css` files must **NEVER** be placed in the root folder.");
                sb.AppendLine("Only config files (package.json, tsconfig.json) and HTML entry points (index.html) belong in root.");
                sb.AppendLine();
            }
            sb.AppendLine("---");
            sb.AppendLine();
        }

        private static string GetFileCategoryForDisplay(string filePath)
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            return ext switch
            {
                ".cs" => "C# Source Files",
                ".csproj" => "Project Files",
                ".sln" or ".slnx" => "Solution Files",
                ".json" => "Configuration Files",
                ".js" or ".ts" => "JavaScript/TypeScript",
                ".jsx" or ".tsx" => "React Components",
                ".css" or ".scss" or ".sass" => "Stylesheets",
                ".html" or ".htm" => "HTML Files",
                ".md" => "Documentation",
                ".xml" => "XML Files",
                ".yml" or ".yaml" => "YAML Configuration",
                ".txt" => "Text Files",
                ".py" => "Python Files",
                ".java" => "Java Files",
                ".cpp" or ".hpp" or ".h" or ".c" => "C/C++ Files",
                ".go" => "Go Files",
                ".rs" => "Rust Files",
                _ => "Other Files"
            };
        }
    }
}
