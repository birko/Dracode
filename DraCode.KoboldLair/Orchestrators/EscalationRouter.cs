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
    /// The route of an escalation (TASK-339, CR-42): a Kobold's or the monitor's alert holds a running task until its run
    /// stops (TASK-269), goes to a person when the decision gate says so (TASK-020), or takes its automatic route within
    /// the task's attempt budget (TASK-288): a WrongApproach plan revision (TASK-173, TASK-026), a Wyvern refinement
    /// (TASK-257), another agent type (TASK-258), each proposed to a person first when the gate asks (TASK-255). Moved out
    /// of <see cref="Drake"/> with the partial files that had split its text and not its state; Drake delegates to it,
    /// and it reads the Drake's state through it.
    /// </summary>
    internal sealed partial class EscalationRouter
    {
        private readonly Drake _drake;

        internal EscalationRouter(Drake drake) => _drake = drake;

        private static KoboldImplementationPlan CopyOfPlan(KoboldImplementationPlan plan) =>
            System.Text.Json.JsonSerializer.Deserialize<KoboldImplementationPlan>(System.Text.Json.JsonSerializer.Serialize(plan))!;

        /// <summary>Carries a revision made on a copy (<see cref="CopyOfPlan"/>) into the live plan.</summary>
        private static void ApplyRevision(KoboldImplementationPlan live, KoboldImplementationPlan revised)
        {
            live.Steps = revised.Steps;
            live.CurrentStepIndex = revised.CurrentStepIndex;
            live.Status = revised.Status;
            live.ErrorMessage = revised.ErrorMessage;
            live.ExecutionLog = revised.ExecutionLog;
            live.UpdatedAt = revised.UpdatedAt;
            live.StepsRenumbered(); // from now, not from when it was proposed: a person may have approved it later (TASK-389)
        }

        private static int FinishedSteps(KoboldImplementationPlan plan) =>
            plan.Steps.Count(s => s.Status is StepStatus.Completed or StepStatus.Skipped);

        private bool EscalatedTaskIsDone(EscalationAlert alert) =>
            !string.IsNullOrEmpty(alert.TaskId) && _drake._taskTracker.GetTaskById(alert.TaskId)?.Status == TaskStatus.Done;

        /// <summary>Closes an escalation nothing acted on: logged, with no plan change and no notification.</summary>
        private void DropEscalation(EscalationAlert alert, string why)
        {
            alert.Status = EscalationStatus.Resolved;
            alert.Resolution = $"Dropped: {why}";
            alert.ResolvedAt = DateTime.UtcNow;
            _drake._logger?.LogInformation("Dropped escalation {AlertId} ({Type}) for task {TaskId}: {Why}",
                alert.Id[..8], alert.Type, alert.TaskId?[..Math.Min(8, alert.TaskId.Length)], why);
        }

        /// <summary>
        /// Handles an escalation alert from a Kobold or the ReasoningMonitor.
        /// Routes to the appropriate upstream agent based on escalation type.
        /// </summary>
        public async Task HandleEscalationAsync(EscalationAlert alert, EscalationDisposition? disposition = null)
        {
            // A run's last reflections can escalate after its task finished: nothing is left to act on, so neither the
            // plan nor the person is troubled with it (TASK-182)
            if (EscalatedTaskIsDone(alert))
            {
                DropEscalation(alert, "the task was already Done");
                return;
            }

            // An escalation on a running task holds it, and is settled once its run stopped (TASK-269); one arriving while
            // another holds the task is absorbed, as for a parked task
            var holds = disposition == null && HoldForEscalation(alert);
            if (disposition == null && !holds && !string.IsNullOrEmpty(alert.TaskId) && IsHeld(alert.TaskId))
            {
                DropEscalation(alert, "another escalation on the task is being settled");
                return;
            }
            try
            {
                if (holds)
                {
                    await WaitForRunToStopAsync(alert.TaskId!);
                    if (EscalatedTaskIsDone(alert))
                    {
                        DropEscalation(alert, "the task finished before its run stopped");
                        return;
                    }
                }
                await SettleEscalationAsync(alert, disposition);
            }
            finally
            {
                if (holds)
                    await ReleaseHoldAsync(alert);
            }
        }

        /// <summary>Whether an escalation's automatic route revises or refines the task: an automatic attempt (TASK-288, CR-13).</summary>
        private static bool ReshapesTask(EscalationAlert alert) =>
            alert.Type is EscalationType.WrongApproach or EscalationType.TaskInfeasible or EscalationType.NeedsSplit
                or EscalationType.MissingDependency
            && !alert.Summary.StartsWith(Drake.AcceptanceReopenSummary, StringComparison.Ordinal);

        private async Task SettleEscalationAsync(EscalationAlert alert, EscalationDisposition? disposition)
        {
            if (await TryRouteToHumanAsync(alert, disposition))
                return;

            // The task used its automatic attempts: a person decides, before any model is asked (TASK-288)
            if (ReshapesTask(alert) && _drake._taskTracker.GetTaskById(alert.TaskId ?? "") is { } budgeted && !AttemptsLeft(budgeted))
            {
                alert.Status = EscalationStatus.Resolved;
                alert.Resolution = "Automatic attempts used up: the task went to a person";
                alert.ResolvedAt = DateTime.UtcNow;
                await GiveUpAttemptsAsync(budgeted, $"{alert.Type}: {alert.Summary}");
                return;
            }

            alert.Status = EscalationStatus.InProgress;
            var resolution = "";

            try
            {
                _drake._logger?.LogWarning(
                    "Handling escalation {AlertId}: {Type} from Kobold {KoboldId} for task {TaskId}",
                    alert.Id[..8], alert.Type, Drake.ShortWorkerId(alert), alert.TaskId?[..8] ?? "unknown");

                switch (alert.Type)
                {
                    case EscalationType.WrongApproach:
                        // Route to Planner for plan revision
                        if (_drake._plannerAgent != null && _drake._planService != null)
                        {
                            var kobold = Guid.TryParse(alert.WorkerId, out var workerId) ? _drake._koboldFactory.GetKobold(workerId) : null;
                            // With no live Kobold holding a plan, the saved one is revised: a parked task whose decision
                            // timed out, a task reopened by orphan recovery, or one reopened after its run ended (TASK-173)
                            var currentPlan = kobold?.ImplementationPlan
                                ?? (!string.IsNullOrEmpty(alert.TaskId)
                                    ? await _drake._planService.LoadPlanAsync(alert.ProjectId, alert.TaskId)
                                    : null);
                            if (currentPlan != null)
                            {
                                // The planner revises a copy: a revision dropped below leaves the live plan untouched
                                var finishedBefore = FinishedSteps(currentPlan);
                                using var planner = await _drake.PlannerForAsync(alert.TaskId, kobold);
                                var revisedPlan = await planner.Agent.RevisePlanAsync(
                                    CopyOfPlan(currentPlan),
                                    alert.ReflectionHistory,
                                    alert);
                                // The run went on during the revision and finished the task: the revision would
                                // replace the plan of finished work, so it is dropped with the escalation (TASK-182)
                                if (EscalatedTaskIsDone(alert))
                                {
                                    DropEscalation(alert, "the task finished while its plan was being revised");
                                    return;
                                }
                                // A step finished meanwhile (TASK-267): the run is making progress, and applying the
                                // revision would replace the step it just finished
                                if (FinishedSteps(currentPlan) > finishedBefore)
                                {
                                    DropEscalation(alert, "a step finished while its plan was being revised");
                                    return;
                                }
                                // Escalations only: a person approves the revision first when the gate says so (TASK-255)
                                if (revisedPlan != null && disposition == null
                                    && _drake._taskTracker.GetTaskById(alert.TaskId ?? "") is { } revising
                                    && ApprovalFor(revising).PlanRevisions
                                    && await ProposeAsync(revising, alert, RevisionProposal(alert, revisedPlan)))
                                    return;
                                if (revisedPlan != null)
                                {
                                    // In place: a running Kobold's plan tools hold the live plan object
                                    ApplyRevision(currentPlan, revisedPlan);
                                    // The task hears what changed and what not to retry (TASK-026)
                                    var note = _drake.ResolutionFeedback ? EscalationResolutionNote.ForRevision(alert, currentPlan) : null;
                                    if (note != null)
                                        currentPlan.ResolutionNotes.Add(note);
                                    if (kobold != null)
                                    {
                                        kobold.ImplementationPlan = currentPlan;
                                        kobold.PlanRevised(note?.Text);
                                    }
                                    // Now, not debounced: the task is rerun at once and its next run loads this plan (TASK-267)
                                    await _drake._planService.SavePlanAsync(currentPlan);
                                    if (ReshapesTask(alert) && _drake._taskTracker.GetTaskById(alert.TaskId ?? "") is { } revised)
                                    {
                                        CountAttempt(revised, $"plan revised after {alert.Type}: {alert.Summary}");
                                        _drake.SaveTasksToFile();
                                    }
                                    resolution = $"Plan revised with {revisedPlan.Steps.Count(s => s.Status == StepStatus.Pending)} new/revised steps";
                                }
                                else
                                {
                                    // The planner gave no plan: a person decides (TASK-269)
                                    if (disposition == null && await AskPersonAfterFailureAsync(alert, "the planner returned no revised plan"))
                                        return;
                                    resolution = "Plan revision returned no changes";
                                }
                            }
                            else
                            {
                                resolution = "No active plan to revise";
                            }
                        }
                        else
                        {
                            resolution = "Planner not available for plan revision";
                        }
                        break;

                    case EscalationType.TaskInfeasible:
                    case EscalationType.NeedsSplit:
                    case EscalationType.MissingDependency:
                        // Wyvern proposes, Drake applies (TASK-257), or a person approves first (TASK-255)
                        if (await RefineEscalatedTaskAsync(alert, disposition) is not { } refined)
                            return;
                        resolution = refined;
                        break;

                    case EscalationType.WrongAgentType:
                        // Another agent type takes the task, or a person decides (TASK-258)
                        if (await ReassignEscalatedTaskAsync(alert, disposition) is not { } reassigned)
                            return;
                        resolution = reassigned;
                        break;
                }

                alert.Status = EscalationStatus.Resolved;
                alert.Resolution = resolution;
                alert.ResolvedAt = DateTime.UtcNow;

                _drake._logger?.LogInformation(
                    "Escalation {AlertId} resolved: {Resolution}",
                    alert.Id[..8], resolution);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogError(ex,
                    "Failed to handle escalation {AlertId}: {Type}",
                    alert.Id[..8], alert.Type);

                // A person decides what the failed automatic answer did not (TASK-269)
                if (disposition == null && await AskPersonAfterFailureAsync(alert, ex.Message))
                    return;

                alert.Status = EscalationStatus.Failed;
                alert.Resolution = $"Error: {ex.Message}";
                alert.ResolvedAt = DateTime.UtcNow;
                resolution = alert.Resolution;
            }

            // Persist task state immediately after escalation to prevent data loss on crash
            try
            {
                _drake.SaveTasksToFile();
            }
            catch (Exception ex)
            {
                _drake._logger?.LogError(ex, "Failed to persist task state after escalation {AlertId}", alert.Id[..8]);
            }

            // Notify Dragon about the escalation
            try
            {
                var projectName = _drake._projectRepository?.GetById(_drake._projectId ?? "")?.Name ?? _drake._projectId ?? "unknown";
                _drake._onEscalationNotify?.Invoke(projectName, alert, resolution);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Failed to send escalation notification");
            }
        }

        /// <summary>
        /// Parks the task when the escalation's disposition (given, or chosen by the policy) is HumanDecisionRequired.
        /// False sends the escalation down its automatic route: an automatic disposition, a task this Drake does not hold
        /// or that already finished, or no decision store. An escalation for a task already parked is absorbed (true).
        /// </summary>
        private async Task<bool> TryRouteToHumanAsync(EscalationAlert alert, EscalationDisposition? disposition)
        {
            var task = string.IsNullOrEmpty(alert.TaskId) ? null : _drake._taskTracker.GetTaskById(alert.TaskId);

            // A parked task waits on its person: a late escalation must not run an automatic route under the open
            // decision. Only an explicit disposition (a timeout, or "Handle it automatically") goes through.
            if (disposition == null && task != null && TaskLifecycle.IsParked(task.Status))
            {
                alert.Status = EscalationStatus.Resolved;
                alert.Resolution = "Already awaiting a human decision";
                alert.ResolvedAt = DateTime.UtcNow;
                _drake._logger?.LogInformation("Escalation {AlertId} for parked task {TaskId} absorbed", alert.Id[..8],
                    task.Id[..Math.Min(8, task.Id.Length)]);
                return true;
            }

            var route = disposition is { } given
                ? new EscalationRoute(given)
                : _drake._dispositionPolicy.Choose(alert, task);
            if (route.Disposition != EscalationDisposition.HumanDecisionRequired)
                return false;

            if (task == null || task.Status is TaskStatus.Done or TaskStatus.Failed)
                return false;

            alert.Status = EscalationStatus.InProgress;
            var decision = new PendingDecision
            {
                Disposition = EscalationDisposition.HumanDecisionRequired,
                Source = PendingDecisionSource.Escalation,
                Question = $"{alert.Type}: {alert.Summary}",
                Escalation = alert,
                Timeout = route.Timeout
            };
            if (await _drake.ParkTaskAsync(task, decision))
                return true;

            // Another escalation parked it first: this one is absorbed, as for any task already parked
            if (TaskLifecycle.IsParked(task.Status))
            {
                alert.Status = EscalationStatus.Resolved;
                alert.Resolution = "Already awaiting a human decision";
                alert.ResolvedAt = DateTime.UtcNow;
                return true;
            }

            alert.Status = EscalationStatus.Pending;
            return false;
        }
    }
}
