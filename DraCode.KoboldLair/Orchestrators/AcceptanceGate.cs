using Birko.VersionControl.Git;
using Birko.AI.Orchestration.Models;
using System.Threading.Channels;
using Birko.AI.Models;
using Birko.EventBus;
using Birko.AI;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Events;
using DraCode.KoboldLair.Factories;
using Birko.AI.Resilience.Services;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Services;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// The acceptance gate of a finished task (TASK-337, CR-42): the acceptance check (TASK-025) and its checkers
    /// (TASK-217), the reopen and its escalation to a person past <c>MaxAcceptanceReopens</c> (TASK-222), the review card
    /// and its answer (FEATURE-031 D4), the advisory findings' fix task (TASK-266), and fix tasks with their rounds
    /// (TASK-223, TASK-288). Moved out of <see cref="Drake"/>, which delegates to it, as does
    /// <see cref="TaskCompletionPipeline"/>; it reads the Drake's state through it.
    /// </summary>
    internal sealed class AcceptanceGate
    {
        private readonly Drake _drake;

        internal AcceptanceGate(Drake drake) => _drake = drake;

        /// <summary>
        /// The acceptance check on a finished task (TASK-025): true lets Done through. Otherwise the task has been
        /// reopened, failed, or parked for a person's review, and the Kobold that finished it is let go so its Done is
        /// not synced again. <paramref name="kobold"/> is null for a task recovered without one.
        /// </summary>
        internal async Task<bool> PassesAcceptanceAsync(TaskRecord task, Kobold? kobold, string? worktreePath)
        {
            _drake.EnsureDescription(task); // the check holds the task to its full description (TASK-268)
            var workspace = kobold?.Agent.Options.WorkingDirectory is { Length: > 0 } w ? w : _drake._worktrees.CodeFolderOrProjects(worktreePath);
            AcceptanceResult result;
            try
            {
                result = string.IsNullOrEmpty(workspace)
                    ? new AcceptanceResult([], ["The task's workspace is unknown, so nothing could be checked."], [])
                    : await _drake._acceptanceService.EvaluateAsync(task, workspace);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Acceptance check could not run for task {TaskId}", task.Id[..Math.Min(8, task.Id.Length)]);
                result = new AcceptanceResult([], [$"The acceptance check could not run: {ex.Message}"], []);
            }

            // Then the checkers, cheapest first (TASK-217, D8, D30), unless the task's own promises already failed it.
            // Acceptance criteria the checkers did not settle go to a person, as before (FEATURE-031 D4, D6)
            // An advisory fix task only tidies comments (TASK-266): judged against the tidied task's description, the checkers
            // found "missing" what it was never meant to touch, so it is held to its own check alone
            if (result.Unmet.Count == 0 && _drake.TaskChecks.Checkers.Count > 0 && !string.IsNullOrEmpty(workspace) && _drake.LifecycleOn
                && task.FixKind != AdvisoryFixKind)
                result = await WithCheckersAsync(task, workspace, result);

            // The checks take minutes: a task cancelled or reassigned meanwhile is neither reopened, parked nor done (TASK-394)
            if (_drake._completion.WasTaken(task, kobold))
                return false;

            if (result.CriteriaToJudge.Count > 0)
                result = result with { NeedsHuman = [.. result.NeedsHuman, .. result.CriteriaToJudge], Criteria = [] };

            if (result.Passed)
            {
                _drake._logger?.LogInformation("Acceptance check passed for task {TaskId} ({Count} checks)",
                    task.Id[..Math.Min(8, task.Id.Length)], result.Checked.Count);
                await FileAdvisoryFindingsAsync(task, result.AdvisoryFindings);
                return true;
            }

            if (!await LeaveNoteForApprovalAsync(task, kobold, worktreePath, unmet: result.Unmet.Count > 0))
                return false;

            _drake._completion.ReleaseFinishedKobold(task, kobold, "acceptance check did not pass");
            if (result.Unmet.Count > 0)
            {
                await ReopenOrEscalateAsync(task, result.Unmet, kobold, worktreePath, advisory: result.AdvisoryFindings);
                return false;
            }

            await ParkForReviewAsync(task, kobold, worktreePath, result);
            return false;
        }

        /// <summary>
        /// The configured reopen limit, whether or not the acceptance check is on: a failed verification step uses it too
        /// (TASK-404).
        /// </summary>
        private int MaxReopens =>
            (_drake._verification ?? new Models.Configuration.VerificationConfiguration()).MaxAcceptanceReopens;

        /// <summary>
        /// Writes the handoff note of a task about to wait on a person's card (TASK-404): its approval marks it Done with its
        /// work long committed, so the diff the note reads is only there now. Done before the Kobold is let go, so a task taken
        /// from it meanwhile is noticed: false then, and the caller leaves the task alone. A task sent back writes a new one.
        /// </summary>
        internal async Task<bool> LeaveNoteForApprovalAsync(TaskRecord task, Kobold? kobold, string? worktreePath, bool unmet)
        {
            var goesToPerson = _drake._pendingDecisions != null
                && (!unmet || _drake.LifecycleOn && task.AcceptanceAttempts >= MaxReopens);
            if (!goesToPerson)
                return true;
            await _drake._completion.WriteHandoffNoteAsync(task, kobold, worktreePath);
            return !_drake._completion.WasTaken(task, kobold);
        }

        /// <summary>
        /// Runs the checkers on a task its own checks did not fail: their findings become unmet promises (the task is
        /// reopened with them), and a checker that could not run goes to a person, never counting as a pass.
        /// </summary>
        private async Task<AcceptanceResult> WithCheckersAsync(TaskRecord task, string workspace, AcceptanceResult own)
        {
            Services.Checks.TaskCheckReport report;
            try
            {
                var projectId = _drake._projectId ?? task.ProjectId ?? "";
                var plan = _drake._planService == null || projectId.Length == 0 ? null : await _drake._planService.LoadPlanAsync(projectId, task.Id);
                var planned = plan?.Steps.SelectMany(s => s.FilesToCreate.Concat(s.FilesToModify)).Distinct().ToList() ?? [];
                var answers = _drake._pendingDecisions == null ? [] : (await _drake._pendingDecisions.GetResolvedForTaskAsync(task.Id))
                    .Where(d => d.ResolutionKind == PendingDecisionResolution.Answered && !string.IsNullOrWhiteSpace(d.Resolution)
                        && d.Source == PendingDecisionSource.AskHuman)
                    .Select(d => $"{PendingDecisionNotification.QuestionText(d)} → {d.Resolution}")
                    .ToList();
                report = await _drake.TaskChecks.RunAsync(new Services.Checks.TaskCheckInput(task, workspace, projectId, planned, answers));
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "The checkers could not run for task {TaskId}", task.Id[..Math.Min(8, task.Id.Length)]);
                return own with { NeedsHuman = [.. own.NeedsHuman, $"The checks could not run: {ex.Message}"] };
            }

            _drake._logger?.LogInformation("Checkers on task {TaskId}: ran {Ran}; {Findings} finding(s), {Advisory} advisory, {Failed} could not run",
                task.Id[..Math.Min(8, task.Id.Length)], string.Join(", ", report.Ran), report.Findings.Count,
                report.AdvisoryFindings.Count, report.CouldNotRun.Count);
            var noted = report.Findings.Concat(report.AdvisoryFindings).ToList();
            // FEATURE-031 D6 (TASK-268): a checker that judges what the task asked (the intent check) settles its acceptance
            // criteria: one it found unmet is among its findings, and the rest are met. Not run, they go to a person
            var settled = report.CriteriaJudged ? own.CriteriaToJudge : [];
            return new AcceptanceResult(
                report.Findings.Select(f => f.ToString()).ToList(),
                [.. own.NeedsHuman, .. report.CouldNotRun],
                [.. own.Checked, .. report.Ran.Where(name => noted.All(f => f.Checker != name)).Select(name => $"The {name} check passed"),
                    .. settled.Select(c => $"Criterion judged by the intent check: {c}")],
                report.AdvisoryFindings.Select(f => f.ToString()).ToList(),
                report.CriteriaJudged ? [] : own.CriteriaToJudge);
        }

        /// <summary>
        /// What no machine could judge goes to a person, with no fallback (FEATURE-031 D4): the work is committed, the
        /// task waits on an Approve / Reject card that never times out, and its feature is not offered for merging,
        /// since that waits for every task to be Done. Without a decision store the task fails rather than pass unchecked.
        /// </summary>
        private async Task ParkForReviewAsync(TaskRecord task, Kobold? kobold, string? worktreePath, AcceptanceResult result)
        {
            if (_drake._pendingDecisions == null)
            {
                await FailAcceptanceAsync(task, $"{ErrorClassifier.AcceptanceFailurePrefix}: it needs a person's review " +
                    "and this server keeps no decisions (SQLite backend only)", null);
                return;
            }

            // With no Kobold (orphan recovery, TASK-286) the work is committed too; nothing left to commit is no failure then
            await _drake._completion.CommitTaskCompletionAsync(kobold, task, worktreePath);
            if (task.Status == TaskStatus.Failed)
                return; // the commit failed and said so; there is nothing reviewed to approve

            var decision = new PendingDecision
            {
                Disposition = EscalationDisposition.HumanDecisionRequired,
                Source = PendingDecisionSource.Approval,
                Question = AcceptanceReview.Question(task, result)
            };
            if (!await _drake.ParkTaskAsync(task, decision, cancelRun: false))
                await FailAcceptanceAsync(task, $"{ErrorClassifier.AcceptanceFailurePrefix}: its review card could not be raised", null);
        }

        /// <summary>The fix kind of the advisory findings' fix task (TASK-266).</summary>
        internal const string AdvisoryFixKind = "advisory";

        /// <summary>
        /// What a reopen note adds after the findings (TASK-266): the advisory ones as optional, and keeping comments and
        /// docs in step with what the fix changes or removes (a removed file had left a docstring stale).
        /// </summary>
        internal static string ReopenAdvice(IReadOnlyList<string>? advisory) =>
            (advisory is { Count: > 0 } ? $"\nAlso, if it is easy (not required): {string.Join(" ", advisory)}" : "")
            + "\nKeep comments and docs consistent with what you change or remove.";

        /// <summary>
        /// A task passed with advisory findings (TASK-266): they go to one low-priority fix task, and the task is done. A fix
        /// task's own advisory findings are only logged, so fix tasks never chain.
        /// </summary>
        private async Task FileAdvisoryFindingsAsync(TaskRecord task, IReadOnlyList<string> advisory)
        {
            if (advisory.Count == 0)
                return;
            if (task.FixesTaskId != null)
            {
                _drake._logger?.LogInformation("Advisory findings on fix task {TaskId}, not filed again: {Findings}",
                    task.Id[..Math.Min(8, task.Id.Length)], string.Join(" ", advisory));
                return;
            }
            try
            {
                await FileFixTaskAsync(task, AdvisoryFixKind, string.Join(" ", advisory), TaskPriority.Low);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Could not file the advisory findings of task {TaskId}", task.Id[..Math.Min(8, task.Id.Length)]);
            }
        }

        /// <summary>
        /// A failed check reopens the task with the unmet criteria (FEATURE-031 D3): its plan is revised through the
        /// WrongApproach route, keeping finished steps, and it returns to the queue. At <c>MaxAcceptanceReopens</c> it
        /// escalates to a person instead (TASK-222, FEATURE-078 D9, D29); a person's note (<paramref name="byPerson"/>)
        /// always reopens it, past the limit too.
        /// </summary>
        internal async Task ReopenOrEscalateAsync(TaskRecord task, IReadOnlyList<string> unmet, Kobold? kobold,
            string? worktreePath = null, bool byPerson = false, IReadOnlyList<string>? advisory = null)
        {
            var summary = string.Join(" ", unmet);
            var max = MaxReopens;
            if (task.AcceptanceAttempts >= max && !byPerson)
            {
                await EscalateAcceptanceAsync(task, unmet, kobold, worktreePath, max);
                return;
            }
            // A reopen is an automatic attempt (TASK-288); a person's note sending it back is not
            if (!byPerson)
            {
                if (!_drake._router.AttemptsLeft(task))
                {
                    await _drake._router.GiveUpAttemptsAsync(task, $"reopen after its checks found: {summary}");
                    return;
                }
                _drake._router.CountAttempt(task, $"reopened after its checks found: {summary}");
            }

            var previous = task.Status;
            task.AcceptanceAttempts++;
            task.Task += $"\n\n{TaskAcceptanceService.ReopenNotePrefix} {task.AcceptanceAttempts}): {summary}" + ReopenAdvice(advisory);
            var alert = new EscalationAlert
            {
                ProjectId = _drake._projectId ?? task.ProjectId ?? "",
                TaskId = task.Id,
                AgentType = task.AssignedAgent,
                WorkerId = kobold?.Id.ToString() ?? "",
                Type = EscalationType.WrongApproach,
                Summary = $"{Drake.AcceptanceReopenSummary}{summary}"
            };
            try
            {
                await _drake._router.HandleEscalationAsync(alert, EscalationDisposition.AutoResolve);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Could not revise the plan of task {TaskId} after a failed acceptance check",
                    task.Id[..Math.Min(8, task.Id.Length)]);
            }

            // The plan's revision is a model call, in which the task may have been cancelled (TASK-394)
            if (!await _drake._completion.UnlessTakenAsync(task, kobold,
                    () => _drake.UpdateTaskWithWalAsync(task, TaskStatus.Unassigned, task.AssignedAgent)))
                return;
            await _drake.SaveTasksToFileAsync();
            _drake.PublishStatusChange(task, previous, $"Acceptance check failed (attempt {task.AcceptanceAttempts}): {summary}");
            _drake._logger?.LogWarning("Task {TaskId} reopened by the acceptance check (attempt {Attempt}/{Max}): {Summary}",
                task.Id[..Math.Min(8, task.Id.Length)], task.AcceptanceAttempts, max, summary);
        }

        /// <summary>
        /// A task whose checks failed past the reopen limit goes to a person (TASK-222, FEATURE-078 D9, D29): its work is
        /// committed and it waits on a card listing every attempt's findings, never timing out. Approve marks it Done, a
        /// note sends it back once more, "Handle it automatically" fails it with a fix task. Without a decision store, or
        /// when the card cannot be raised, it fails with the fix task as before.
        /// </summary>
        private async Task EscalateAcceptanceAsync(TaskRecord task, IReadOnlyList<string> unmet, Kobold? kobold,
            string? worktreePath, int max)
        {
            var summary = string.Join(" ", unmet);
            var failure = $"{ErrorClassifier.AcceptanceFailurePrefix} after {max} reopen(s): {summary}";
            // Without the lifecycle layer the person's escalation card (TASK-222) is not offered: it fails as before
            if (_drake._pendingDecisions == null || !_drake.LifecycleOn)
            {
                await FailAcceptanceAsync(task, failure, unmet);
                return;
            }

            await _drake._completion.CommitTaskCompletionAsync(kobold, task, worktreePath);
            if (task.Status == TaskStatus.Failed)
                return; // the commit failed and said so

            var decision = new PendingDecision
            {
                Disposition = EscalationDisposition.HumanDecisionRequired,
                Source = PendingDecisionSource.Approval,
                Question = AcceptanceReview.EscalationQuestion(task, unmet),
                // Marks the card as an escalation and keeps what a fix task would name
                Escalation = new EscalationAlert
                {
                    ProjectId = _drake._projectId ?? task.ProjectId ?? "",
                    TaskId = task.Id,
                    AgentType = task.AssignedAgent,
                    WorkerId = kobold?.Id.ToString() ?? "",
                    Type = EscalationType.WrongApproach,
                    Summary = summary
                }
            };
            if (!await _drake.ParkTaskAsync(task, decision, cancelRun: false))
            {
                await FailAcceptanceAsync(task, failure, unmet);
                return;
            }
            _drake._logger?.LogWarning("Task {TaskId} failed its checks {Count} times; escalated to a person: {Summary}",
                task.Id[..Math.Min(8, task.Id.Length)], task.AcceptanceAttempts + 1, summary);
        }

        /// <summary>
        /// Files a fix task for <paramref name="failed"/> (TASK-223, FEATURE-078 D14): <paramref name="kind"/> is what failed
        /// (<c>failure</c> when recovery gave up, <c>monitor-…</c> for a repeated monitor alert), <paramref name="what"/> says
        /// how. It takes the failed task's priority and feature, so it works in the branch that holds the task's files (TASK-371),
        /// and is worked before other work of that priority. Returns null when a fix
        /// of that kind for that task already stands: one not Done (a failed fix still stands), or one Done since the task
        /// last changed, which reopens it at the next pick.
        /// </summary>
        internal async Task<TaskRecord?> FileFixTaskAsync(TaskRecord failed, string kind, string what, TaskPriority? priority = null)
        {
            // Fix tasks for failures and alerts are the lifecycle layer's (TASK-211); the acceptance check's own predates it
            if (kind != "acceptance" && !_drake.LifecycleOn)
                return null;
            var standing = _drake._taskTracker.GetAllTasks().Any(t => t.FixesTaskId == failed.Id && t.FixKind == kind &&
                (t.Status != TaskStatus.Done || t.UpdatedAt >= failed.UpdatedAt));
            if (standing)
                return null;

            var shortId = failed.Id[..Math.Min(8, failed.Id.Length)];
            var name = Drake.TaskToken(failed.Task) is { } token ? $"task {token} ({shortId})" : $"task {shortId}";
            // The failed task's text without its own [token] and dependency clause, so the fix never reads as that task when
            // dependencies are matched by "[token]"
            var description = Drake.DependsOnClause.Replace(Drake.LeadingToken.Replace(failed.Task, ""), "").Trim();
            var fix = _drake._taskTracker.AddTask(
                $"[fix-{shortId}-{Guid.NewGuid().ToString("N")[..6]}] " +
                (kind == AdvisoryFixKind
                    ? $"Tidy what the checks noted on {name} ({kind}; the task itself is done): {what}\n\n"
                    : $"Fix what made {name} fail ({kind}): {what}\n\n") +
                (kind == AdvisoryFixKind ? TaskAcceptanceService.TidiedTaskMarker : "The failed task: ") + description,
                priority ?? failed.Priority, dependencies: new List<string>(), featureId: failed.FeatureId);
            fix.FixesTaskId = failed.Id;
            fix.FixKind = kind;
            fix.ProjectId = failed.ProjectId ?? _drake._projectId;
            await _drake.SaveTasksToFileAsync();
            _drake._logger?.LogWarning("Filed fix task {FixId} for task {TaskId} ({Kind}): {What}",
                fix.Id[..Math.Min(8, fix.Id.Length)], shortId, kind, what);
            return fix;
        }


        /// <summary>
        /// Sends each failed task whose fix finished since it failed back to run, with its retries cleared (TASK-223).
        /// Each such rerun is an automatic attempt, which the fix does not clear (TASK-288, CR-12): a task whose attempts
        /// are used up is not reopened but returned in <c>Spent</c>, for the caller to give up on. One already given up on
        /// stays failed: a person may have chosen that (TASK-393).
        /// </summary>
        internal (bool Reopened, List<TaskRecord> Spent) ReopenFixedTasks()
        {
            var all = _drake._taskTracker.GetAllTasks();
            var reopened = false;
            var spent = new List<TaskRecord>();
            foreach (var failed in all.Where(t => t.Status == TaskStatus.Failed))
            {
                if (!all.Any(f => f.FixesTaskId == failed.Id && f.Status == TaskStatus.Done && f.UpdatedAt >= failed.UpdatedAt))
                    continue;
                if (failed.ErrorMessage?.StartsWith(ErrorClassifier.AttemptsSpentPrefix, StringComparison.OrdinalIgnoreCase) == true)
                    continue;
                if (!_drake._router.AttemptsLeft(failed))
                {
                    spent.Add(failed);
                    continue;
                }
                _drake._router.CountAttempt(failed, $"rerun after its fix task was done (it had failed: {failed.ErrorMessage})");
                failed.RetryCount = 0;
                failed.AcceptanceAttempts = 0;
                failed.NextRetryAt = null;
                failed.LastRetryAttempt = null;
                _drake._taskTracker.ClearError(failed);
                _drake._taskTracker.UpdateTask(failed, TaskStatus.Unassigned);
                reopened = true;
                _drake._logger?.LogInformation("Task {TaskId} runs again: its fix task is done", failed.Id[..Math.Min(8, failed.Id.Length)]);
            }
            return (reopened, spent);
        }

        /// <summary>The fix rounds, from the reload: a task whose attempts are used up goes to a person (TASK-288).</summary>
        internal async Task ReopenFixedTasksAsync()
        {
            var (reopened, spent) = ReopenFixedTasks();
            foreach (var task in spent)
                await _drake._router.GiveUpAttemptsAsync(task, "rerun after its fix task was done");
            if (reopened && spent.Count == 0)
                await _drake.SaveTasksToFileAsync();
        }

        /// <summary>
        /// How many tasks wait on the task <paramref name="fix"/> fixes, directly or through others (TASK-223): a fix task's
        /// impact. Zero for any other task.
        /// </summary>
        internal int FixImpact(TaskRecord fix, IReadOnlyList<TaskRecord> all)
        {
            if (fix.FixesTaskId is not { } target || all.FirstOrDefault(t => t.Id == target) is not { } failed ||
                Drake.TaskToken(failed.Task) is not { } token)
                return 0;
            var waiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var frontier = new Queue<string>([token]);
            while (frontier.Count > 0)
            {
                var current = frontier.Dequeue();
                foreach (var task in all.Where(t => t.Status != TaskStatus.Done))
                {
                    var deps = task.Dependencies.Count > 0 ? task.Dependencies : Drake.ParseDependenciesFromDescription(task.Task);
                    if (!deps.Contains(current, StringComparer.OrdinalIgnoreCase) || Drake.TaskToken(task.Task) is not { } own) continue;
                    if (waiting.Add(own)) frontier.Enqueue(own);
                }
            }
            return waiting.Count;
        }

        /// <summary>Fails the task for good; with <paramref name="unmet"/>, files one fix task naming it.</summary>
        private async Task FailAcceptanceAsync(TaskRecord task, string error, IReadOnlyList<string>? unmet)
        {
            if (task.Status == TaskStatus.Cancelled)
                return; // cancelled while it was checked, so its card could not be raised (TASK-393)
            var previous = task.Status;
            await _drake.UpdateTaskWithWalAsync(task, TaskStatus.Failed, task.AssignedAgent, error);

            if (unmet is { Count: > 0 })
            {
                // A fix task like any other (TASK-231): linked to the task, never quoting its [tag], and when Done it
                // reruns the task with its checks afresh
                var priority = unmet.Any(u => u.StartsWith("Export ", StringComparison.Ordinal))
                    ? TaskPriority.Critical
                    : TaskPriority.High;
                await FileFixTaskAsync(task, "acceptance", $"the acceptance check found unmet: {string.Join(" ", unmet)}", priority);
            }

            await _drake.SaveTasksToFileAsync();
            _drake.PublishStatusChange(task, previous, error);
            _drake._logger?.LogWarning("Task {TaskId} failed the acceptance check: {Error}", task.Id[..Math.Min(8, task.Id.Length)], error);
        }

        /// <summary>
        /// A person's answer to a finished task's review card (FEATURE-031 D4): "Approve…" marks it Done, keeping any
        /// remark on the decision; anything else rejects it, the note taking the reopen path as the unmet criterion.
        /// </summary>
        internal async Task ApplyReviewAsync(TaskRecord task, PendingDecision decision)
        {
            if (!TaskLifecycle.IsParked(task.Status))
                return;

            var answer = decision.Resolution ?? "";
            if (AcceptanceReview.IsEscalation(decision) && answer == PendingDecisionNotification.HandleAutomatically)
            {
                var max = MaxReopens;
                var summary = decision.Escalation!.Summary;
                await FailAcceptanceAsync(task, $"{ErrorClassifier.AcceptanceFailurePrefix} after {max} reopen(s): {summary}", [summary]);
                return;
            }
            if (!AcceptanceReview.IsApproval(answer))
            {
                // Still parked here, so the WrongApproach route revises the task's saved plan. A person may send it
                // back past the reopen limit
                await ReopenOrEscalateAsync(task, [$"A person rejected the finished work: {AcceptanceReview.Note(answer)}"], null,
                    byPerson: true);
                return;
            }

            await _drake.UpdateTaskWithWalAsync(task, TaskStatus.Done, task.AssignedAgent);
            if (!string.IsNullOrWhiteSpace(task.Provider))
                _drake._circuitBreaker?.RecordSuccess(task.Provider);
            if (!string.IsNullOrEmpty(_drake._projectId) && _drake._planService != null)
                _ = _drake._planService.DeleteConversationCheckpointAsync(_drake._projectId, task.Id);
            await _drake.SaveTasksToFileAsync();
            _drake.PublishStatusChange(task, TaskStatus.Verify, null);
            _drake._logger?.LogInformation("Task {TaskId} approved by a person", task.Id[..Math.Min(8, task.Id.Length)]);
        }
    }
}
