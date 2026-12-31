using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// A change answering an escalation waits for a person when the project's gate says so (TASK-255, FEATURE-029): a
    /// plan revision (<c>PlanRevisionApproval</c>) or a task refinement (<c>TaskRefinementApproval</c>). The task is
    /// parked on a <see cref="PendingDecisionSource.Proposal"/> card showing the change, and the old plan or task stays in
    /// force until the person answers:
    /// <list type="bullet">
    /// <item><b>Apply</b> applies the change.</item>
    /// <item><b>Reject</b> keeps everything as it was, and the task resumes hearing the person's words.</item>
    /// <item><b>Ask for another proposal</b> (or free text) asks the planner or Wyvern again with the person's words, on a
    /// new card.</item>
    /// </list>
    /// A timeout applies the change. Only escalations reach a card: a change made for an explicit disposition (the
    /// acceptance check's reopen, an overturn, a person's "Handle it automatically", a timeout) is applied at once.
    /// </summary>
    internal partial class EscalationRouter
    {
        /// <summary>
        /// Tasks whose answered proposal card is being replaced by another proposal (TASK-260): their old decision is
        /// resolved while the planner or Wyvern writes the new one, and a reload meanwhile must not unpark them.
        /// </summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reproposing = new();

        internal bool IsReproposing(string taskId) => _reproposing.ContainsKey(taskId);

        private ProposalApproval ApprovalFor(TaskRecord task)
        {
            try
            {
                return _drake.ProposalPolicy?.ApprovalFor(task.ProjectId ?? _drake._projectId ?? "") ?? new ProposalApproval();
            }
            catch (Exception ex)
            {
                // Today's behaviour rather than a stuck escalation
                _drake._logger?.LogWarning(ex, "Could not read the proposal approval policy; applying changes at once");
                return new ProposalApproval();
            }
        }

        /// <summary>Parks the task on a card holding <paramref name="proposal"/>; false when it could not be parked.</summary>
        private async Task<bool> ProposeAsync(TaskRecord task, EscalationAlert alert, ChangeProposal proposal)
        {
            alert.Status = EscalationStatus.InProgress;
            var decision = ProposalDecision(task, alert, proposal);
            if (await _drake.ParkTaskAsync(task, decision))
            {
                _drake._logger?.LogInformation("Task {TaskId}: {Kind} waits for a person's approval", task.Id[..Math.Min(8, task.Id.Length)], proposal.Kind);
                return true;
            }
            alert.Status = EscalationStatus.Pending;
            return false;
        }

        private PendingDecision ProposalDecision(TaskRecord task, EscalationAlert alert, ChangeProposal proposal) => new()
        {
            Disposition = EscalationDisposition.HumanDecisionRequired,
            Source = PendingDecisionSource.Proposal,
            Question = $"Apply this {(proposal.Kind == ChangeProposal.PlanRevision ? "plan revision" : "task refinement")}? " +
                       $"It answers an escalation ({alert.Type}: {alert.Summary}).\n{proposal.Description}\nWhy: {proposal.Reason}",
            Escalation = alert,
            ProposalJson = proposal.ToJson(),
            Timeout = ApprovalFor(task).Timeout
        };

        private static ChangeProposal RevisionProposal(EscalationAlert alert, KoboldImplementationPlan revised) => new()
        {
            Kind = ChangeProposal.PlanRevision,
            Description = EscalationResolutionNote.DescribeSteps(revised, "The remaining steps would be:").TrimEnd(),
            Reason = ReflectionBlockers.Latest(alert.ReflectionHistory) ?? alert.Summary,
            RevisedPlan = revised
        };

        private ChangeProposal RefinementProposal(TaskRecord task, WyvernRefinementResult refinement)
        {
            var tag = Drake.TaskToken(task.Task) ?? "this task";
            var description = refinement.Action switch
            {
                RefinementAction.Split =>
                    $"Split {tag}: {string.Join("; ", refinement.Subtasks.Select((p, i) => $"part {i + 1}: {p.Title}"))} run first, " +
                    $"in order; then {tag} only does: {refinement.Remaining}",
                RefinementAction.AddDependency when refinement.DependsOn != null => $"{tag} would wait on {refinement.DependsOn}",
                RefinementAction.AddDependency =>
                    $"A new task would be added for {tag} to wait on: {refinement.NewDependency!.Title}. {refinement.NewDependency.Description}",
                RefinementAction.ReviseComplexity => $"{tag} would read: {refinement.Revised}",
                RefinementAction.Remove => $"{tag} would be cancelled",
                _ => "No change"
            };
            return new ChangeProposal
            {
                Kind = ChangeProposal.TaskRefinement,
                Description = description,
                Reason = refinement.Reason,
                Refinement = refinement
            };
        }

        /// <summary>A person's answer to a proposal card (the decision is already resolved in the store).</summary>
        internal async Task AnswerProposalAsync(TaskRecord task, PendingDecision decision, string answer)
        {
            var proposal = ChangeProposal.Of(decision);
            var alert = decision.Escalation;
            var (verb, words) = ChangeProposal.Read(answer);
            if (proposal == null || alert == null)
            {
                await _drake.UnparkAsync(task);
                return;
            }

            switch (verb)
            {
                case ChangeProposal.Apply:
                    await _drake.UnparkAsync(task);
                    await ApplyProposalAsync(task, alert, proposal);
                    break;

                case ChangeProposal.Reject:
                    alert.Status = EscalationStatus.Resolved;
                    alert.Resolution = $"A person rejected the {proposal.Kind.Replace('_', ' ')}" + (words.Length > 0 ? $": {words}" : "");
                    alert.ResolvedAt = DateTime.UtcNow;
                    await _drake.UnparkAsync(task);
                    break;

                default:
                    _reproposing[task.Id] = 0;
                    try
                    {
                        await ProposeAgainAsync(task, alert, proposal, words);
                    }
                    finally
                    {
                        _reproposing.TryRemove(task.Id, out _);
                    }
                    break;
            }
        }

        private static bool SameSteps(ImplementationPlan a, ImplementationPlan b) =>
            a.Steps.Select(s => (s.Title, s.Status)).SequenceEqual(b.Steps.Select(s => (s.Title, s.Status)));

        /// <summary>Applies a proposal the person approved, or whose card timed out.</summary>
        internal async Task ApplyProposalAsync(TaskRecord task, EscalationAlert alert, ChangeProposal proposal, bool timedOut = false)
        {
            string resolution;
            if (proposal.Kind == ChangeProposal.TaskRefinement && proposal.Refinement != null)
            {
                resolution = await ApplyRefinementAsync(task, alert, proposal.Refinement);
            }
            else if (proposal.RevisedPlan != null && _drake._planService != null && !string.IsNullOrEmpty(_drake._projectId)
                     && await _drake._planService.LoadPlanAsync(_drake._projectId, task.Id) is { } plan)
            {
                ApplyRevision(plan, proposal.RevisedPlan);
                if (_drake.ResolutionFeedback)
                    plan.ResolutionNotes.Add(EscalationResolutionNote.ForRevision(alert, plan));
                await _drake._planService.SavePlanAsync(plan);
                if (timedOut) // nobody approved it, so it is an automatic attempt like any other (TASK-393)
                {
                    CountAttempt(task, $"plan revised after {alert.Type}, its card unanswered: {alert.Summary}");
                    _drake.SaveTasksToFile();
                }
                resolution = $"Plan revised with {plan.Steps.Count(s => s.Status == StepStatus.Pending)} new/revised steps (approved)";
            }
            else
            {
                resolution = "The approved revision found no plan to revise";
            }
            alert.Status = EscalationStatus.Resolved;
            alert.Resolution = resolution;
            alert.ResolvedAt = DateTime.UtcNow;
            _drake._logger?.LogInformation("Task {TaskId}: approved change applied: {Resolution}", task.Id[..Math.Min(8, task.Id.Length)], resolution);
        }

        /// <summary>
        /// The person asked for another proposal: the planner or Wyvern is asked again with their words, and the task
        /// stays parked on a new card. With nothing new to propose, the task resumes as it was.
        /// </summary>
        private async Task ProposeAgainAsync(TaskRecord task, EscalationAlert alert, ChangeProposal previous, string words)
        {
            if (words.Length > 0)
                alert.Summary += $" A person asked for another proposal: {words}";

            ChangeProposal? next = null;
            if (previous.Kind == ChangeProposal.TaskRefinement && _drake._wyvern != null)
            {
                var refinement = await ProposeRefinementAsync(task, alert);
                if (refinement.Action != RefinementAction.NoChange)
                    next = RefinementProposal(task, refinement);
            }
            else if (previous.Kind == ChangeProposal.PlanRevision && _drake._plannerAgent != null && _drake._planService != null
                     && !string.IsNullOrEmpty(_drake._projectId) && await _drake._planService.LoadPlanAsync(_drake._projectId, task.Id) is { } plan)
            {
                // No plan, or the same steps again, is no new proposal
                using var planner = await _drake.PlannerForAsync(task.Id, null);
                var revised = await planner.Agent.RevisePlanAsync(CopyOfPlan(plan), alert.ReflectionHistory, alert);
                if (revised != null && !SameSteps(revised, plan)
                    && !(previous.RevisedPlan is { } shown && SameSteps(revised, shown)))
                    next = RevisionProposal(alert, revised);
            }

            // A new proposal too large to store is as none (TASK-167)
            var decision = next == null || _drake._pendingDecisions == null ? null : ProposalDecision(task, alert, next);
            if (decision != null)
            {
                decision.TaskId = task.Id;
                decision.ProjectId = _drake._projectId ?? task.ProjectId ?? "";
                try
                {
                    await _drake._pendingDecisions!.CreateAsync(decision);
                }
                catch (DecisionTooLargeException ex)
                {
                    _drake._logger?.LogError(ex, "Task {TaskId}: the new proposal is too large to store", task.Id[..Math.Min(8, task.Id.Length)]);
                    decision = null;
                }
            }

            if (decision == null)
            {
                alert.Status = EscalationStatus.Resolved;
                alert.Resolution = "A person asked for another proposal; none came, so the task resumes as it was";
                alert.ResolvedAt = DateTime.UtcNow;
                await _drake.UnparkAsync(task);
                return;
            }

            // Still parked: the new card replaces the answered one
            _drake.RaiseDecisionCallback(_drake._onDecisionRequired, decision);
            _drake._logger?.LogInformation("Task {TaskId}: another {Kind} proposed on decision {DecisionId}",
                task.Id[..Math.Min(8, task.Id.Length)], next!.Kind, decision.Id[..8]);
        }
    }
}
