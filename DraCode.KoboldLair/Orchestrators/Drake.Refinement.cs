using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;
using Microsoft.Extensions.Logging;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// Applies Wyvern's refinement of a task that escalated TaskInfeasible, NeedsSplit or MissingDependency (TASK-257,
    /// FEATURE-032 D3): a split narrows the task, which then waits on its new parts; a missing dependency is an existing
    /// task of the area or a new one; a revision rewrites the task for a fresh plan; a removal cancels it. Any change
    /// stops the task's run at once, and the task hears what was done (TASK-026's note). No change, or a proposal that
    /// cannot be applied, leaves the task and its run alone.
    /// </summary>
    public partial class Drake
    {
        /// <summary>Kobolds Drake took their task from (a refinement or a cancel): their runs' ends write nothing.</summary>
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _settledKobolds = new();

        /// <summary>
        /// Stops every run of <paramref name="task"/> and releases its Kobolds, none of which writes the task's state again.
        /// </summary>
        private void TakeTaskFromItsKobolds(TaskRecord task)
        {
            CancelRun(task.Id);
            if (Guid.TryParse(task.Id, out var taskId))
            {
                foreach (var kobold in _koboldFactory.GetAllKobolds().Where(k => k.TaskId == taskId).ToList())
                {
                    _settledKobolds[kobold.Id] = 0;
                    UnsummonKobold(kobold.Id);
                }
            }
            _taskToKoboldMap.TryRemove(task.Id, out _);
        }

        /// <summary>
        /// The automatic route of a refinement escalation. Null when the proposal went to a person for approval
        /// (TASK-255), whose decision now holds the task; otherwise the resolution.
        /// </summary>
        private async Task<string?> RefineEscalatedTaskAsync(EscalationAlert alert, EscalationDisposition? disposition)
        {
            if (_wyvern == null || string.IsNullOrEmpty(alert.TaskId))
                return "Wyvern not available for task refinement";
            var task = _taskTracker.GetTaskById(alert.TaskId);
            if (task == null)
                return $"Task {alert.TaskId} not found in tracker";

            var proposal = await ProposeRefinementAsync(task, alert);

            // The run went on meanwhile: a finished, cancelled or parked task is not changed under it
            if (task.Status is TaskStatus.Done or TaskStatus.Cancelled || TaskLifecycle.IsParked(task.Status))
                return $"Wyvern refinement: no change — the task became {TaskLifecycle.State(task.Status)} meanwhile";

            // An unusable answer is no decision: a person makes it (TASK-269)
            if (proposal.Problem != null && disposition == null
                && await AskPersonAfterFailureAsync(alert, $"Wyvern's refinement was unusable ({proposal.Problem})"))
                return null;
            if (proposal.Action == RefinementAction.NoChange)
                return $"Wyvern refinement: no change — {proposal.Problem ?? proposal.Reason}";

            // A part of a split is not split again without a person (TASK-288, CR-13): parts of parts never end
            if (proposal.Action == RefinementAction.Split && disposition == null && IsSplitPart(task))
            {
                const string why = "the task is already a part of a split, and a part is not split again without a person";
                if (await AskPersonAfterFailureAsync(alert, why))
                    return null;
                return $"Wyvern refinement: no change — {why}";
            }

            // Escalations only: a change made for a person's own answer or a timeout is not sent back to them (TASK-255)
            if (disposition == null && ApprovalFor(task).TaskRefinements
                && await ProposeAsync(task, alert, RefinementProposal(task, proposal)))
                return null;

            return await ApplyRefinementAsync(task, alert, proposal);
        }

        private static readonly System.Text.RegularExpressions.Regex SplitPartTag = new(@"-s\d+$");

        /// <summary>Whether the task is a part a split made (its tag ends <c>-sN</c>).</summary>
        private static bool IsSplitPart(TaskRecord task) => TaskToken(task.Task) is { } tag && SplitPartTag.IsMatch(tag);

        /// <summary>Asks Wyvern how to refine the task, with the task's text and its area's tasks; changes nothing.</summary>
        private Task<WyvernRefinementResult> ProposeRefinementAsync(TaskRecord task, EscalationAlert alert)
        {
            // Extract area from task file path (e.g., "frontend-tasks.md" → "frontend")
            var area = Path.GetFileNameWithoutExtension(_outputMarkdownPath)
                .Replace("-tasks", "", StringComparison.OrdinalIgnoreCase);
            var areaTasks = _taskTracker.GetAllTasks().Where(t => t.Id != task.Id)
                .Select(t => $"{FirstLine(t.Task)} — {TaskLifecycle.State(t.Status)}").ToList();
            return _wyvern!.RefineTaskAsync(task.Id, area, alert, alert.ReflectionHistory, task.Task, areaTasks);
        }

        /// <summary>Applies Wyvern's proposal to the task; returns the resolution.</summary>
        private async Task<string> ApplyRefinementAsync(TaskRecord task, EscalationAlert alert, WyvernRefinementResult proposal)
        {
            if (proposal.Action == RefinementAction.Remove)
            {
                var cancel = await CancelTaskAsync(task.Id, $"removed by Wyvern: {proposal.Reason}");
                return cancel.Outcome == TaskCancelOutcome.Cancelled
                    ? $"Wyvern refinement: removed — {proposal.Reason}"
                    : $"Wyvern refinement: no change — the task could not be cancelled ({cancel.Outcome})";
            }

            var tag = TaskToken(task.Task);
            var body = TaskBody(task.Task);
            var dependencies = (task.Dependencies.Count > 0 ? task.Dependencies : ParseDependenciesFromDescription(task.Task)).ToList();
            var prefix = tag ?? $"t{task.Id[..Math.Min(6, task.Id.Length)]}";

            switch (proposal.Action)
            {
                case RefinementAction.Split:
                {
                    var partTags = new List<string>();
                    foreach (var part in proposal.Subtasks)
                    {
                        var partTag = FreeTag($"{prefix}-s");
                        var partDependencies = partTags.Count == 0 ? dependencies.ToList() : [.. dependencies, partTags[^1]];
                        AddRefinedTask(task, partTag, part, partDependencies);
                        partTags.Add(partTag);
                    }
                    var narrowed = dependencies.Concat(partTags).ToList();
                    _taskTracker.Rewrite(task, Compose(tag, proposal.Remaining!, narrowed), narrowed);
                    var what = $"the task was split; {string.Join(" and ", partTags.Zip(proposal.Subtasks, (t, p) => $"{t} ({p.Title})"))} " +
                               $"run first, and this task now only does: {proposal.Remaining}";
                    await ResetRefinedTaskAsync(task, alert, freshPlan: true, what, proposal.Reason);
                    return $"Wyvern refinement: split into {string.Join(", ", partTags)} — {proposal.Reason}";
                }

                case RefinementAction.AddDependency:
                {
                    string dependencyTag;
                    if (proposal.DependsOn is { } named)
                    {
                        var refusal = DependencyRefusal(task, tag, named, dependencies);
                        if (refusal != null)
                            return $"Wyvern refinement: no change — dependency {named} {refusal}";
                        dependencyTag = TaskToken(_taskTracker.GetAllTasks().First(t => TaskTags.Is(t.Task, named)).Task)!;
                    }
                    else
                    {
                        dependencyTag = FreeTag($"{prefix}-d");
                        AddRefinedTask(task, dependencyTag, proposal.NewDependency!, dependencies.ToList());
                    }
                    var waiting = dependencies.Append(dependencyTag).ToList();
                    _taskTracker.Rewrite(task, Compose(tag, body, waiting), waiting);
                    var what = proposal.DependsOn != null
                        ? $"the task now waits on {dependencyTag}, and resumes when it is done"
                        : $"a new task {dependencyTag} ({proposal.NewDependency!.Title}) was added, and this task waits on it";
                    await ResetRefinedTaskAsync(task, alert, freshPlan: false, what, proposal.Reason);
                    return $"Wyvern refinement: waits on {dependencyTag} — {proposal.Reason}";
                }

                case RefinementAction.ReviseComplexity:
                {
                    _taskTracker.Rewrite(task, Compose(tag, proposal.Revised!, dependencies), dependencies);
                    await ResetRefinedTaskAsync(task, alert, freshPlan: true, $"the task was rewritten as: {proposal.Revised}", proposal.Reason);
                    return $"Wyvern refinement: revised — {proposal.Reason}";
                }

                default:
                    return $"Wyvern refinement: no change — {proposal.Action} is not applied";
            }
        }

        /// <summary>Why <paramref name="named"/> cannot become the task's dependency, or null when it can.</summary>
        private string? DependencyRefusal(TaskRecord task, string? tag, string named, List<string> dependencies)
        {
            var all = _taskTracker.GetAllTasks();
            var target = all.FirstOrDefault(t => TaskTags.Is(t.Task, named));
            if (target == null)
                return "is not a task of this area";
            if (target.Id == task.Id)
                return "is the task itself";
            if (dependencies.Contains(named, StringComparer.OrdinalIgnoreCase))
                return "is already a dependency";
            if (tag != null && WaitsOn(target, tag, all, new HashSet<string>()))
                return $"waits on {tag} itself";
            return null;
        }

        /// <summary>Whether <paramref name="task"/> depends on <paramref name="tag"/>, directly or through others.</summary>
        private static bool WaitsOn(TaskRecord task, string tag, IReadOnlyList<TaskRecord> all, HashSet<string> seen)
        {
            if (!seen.Add(task.Id))
                return false;
            var deps = task.Dependencies.Count > 0 ? task.Dependencies : ParseDependenciesFromDescription(task.Task);
            foreach (var dep in deps)
            {
                if (string.Equals(dep, tag, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (all.FirstOrDefault(t => TaskTags.Is(t.Task, dep)) is { } next && WaitsOn(next, tag, all, seen))
                    return true;
            }
            return false;
        }

        private void AddRefinedTask(TaskRecord original, string tag, RefinedTask refined, List<string> dependencies)
        {
            var added = _taskTracker.AddTask(Compose(tag, $"{refined.Title.TrimEnd('.')}. {refined.Description}", dependencies),
                original.Priority, dependencies);
            added.ProjectId = original.ProjectId ?? _projectId;
        }

        /// <summary>
        /// Sends a rewritten task back to be picked up: its runs stopped, its plan kept or replaced, its old conversation
        /// dropped with a replaced plan, and the note of what was done stored for its next run.
        /// </summary>
        private async Task ResetRefinedTaskAsync(TaskRecord task, EscalationAlert alert, bool freshPlan, string what, string reason)
        {
            // The live plan, when a Kobold holds it, so the stopped run's own save keeps these changes
            var plan = (Guid.TryParse(alert.WorkerId, out var workerId) ? _koboldFactory.GetKobold(workerId)?.ImplementationPlan : null)
                       ?? (_planService != null && !string.IsNullOrEmpty(_projectId) ? await _planService.LoadPlanAsync(_projectId, task.Id) : null);

            var previous = task.Status;
            TakeTaskFromItsKobolds(task);
            _taskTracker.ClearError(task);
            CountAttempt(task, $"refined by Wyvern after {alert.Type}: {what}"); // an automatic attempt (TASK-288)
            if (freshPlan)
                await ResetSpendCountAsync(task); // new work on a fresh plan, measured from here (TASK-027)
            await UpdateTaskWithWalAsync(task, TaskStatus.Unassigned, task.AssignedAgent);
            await SaveTasksToFileAsync();
            PublishStatusChange(task, previous, $"Refined by Wyvern: {reason}");

            if (_planService == null || string.IsNullOrEmpty(_projectId))
                return;
            var note = ResolutionFeedback ? EscalationResolutionNote.ForRefinement(alert, what, reason) : null;
            if (plan == null && note == null)
                return;
            // A task with no plan yet keeps the note on a replaced stub, which the next plan takes over
            plan ??= new KoboldImplementationPlan
            {
                ProjectId = _projectId, TaskId = task.Id, TaskDescription = task.Task, Status = PlanStatus.Failed
            };
            if (freshPlan)
            {
                plan.Status = PlanStatus.Failed;
                plan.ErrorMessage = "Replaced: the task was refined";
            }
            if (note != null)
                plan.ResolutionNotes.Add(note);
            await _planService.SavePlanAsync(plan);
            if (freshPlan)
                await _planService.DeleteConversationCheckpointAsync(_projectId, task.Id);
        }

        /// <summary>A tag of the form <paramref name="prefix"/>N, the first no task of the area holds.</summary>
        private string FreeTag(string prefix)
        {
            var all = _taskTracker.GetAllTasks();
            for (var n = 1; ; n++)
            {
                var candidate = $"{prefix}{n}";
                if (!all.Any(t => TaskTags.Is(t.Task, candidate)))
                    return candidate;
            }
        }

        private static string Compose(string? tag, string body, IReadOnlyCollection<string> dependencies) =>
            (tag == null ? "" : $"[{tag}] ") + body.Trim() +
            (dependencies.Count > 0 ? $" (depends on: {string.Join(", ", dependencies)})" : "");

        /// <summary>A task's text without its tag and dependency clause.</summary>
        private static string TaskBody(string text) => DependsOnClause.Replace(LeadingToken.Replace(text, ""), "").Trim();

        private static string FirstLine(string text)
        {
            var line = text.Split('\n', 2)[0].Trim();
            return line.Length > 160 ? line[..160] + "…" : line;
        }
    }
}
