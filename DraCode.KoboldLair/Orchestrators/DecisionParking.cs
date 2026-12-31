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
    /// A task waiting on a person's decision (TASK-338, CR-42): parking it on a stored decision (TASK-019), reconciling
    /// the Drake's tasks with the store on every reload, expiring decisions past their timeout (FEATURE-027 D4),
    /// resolving a person's answer (TASK-020) including reviews, proposals and budget cards, a Kobold's
    /// <c>ask_human</c> up the question chain (TASK-021, TASK-202), an overturned agent answer (TASK-208), the answers a
    /// task hears on resume (TASK-022, TASK-175) and the decision cards' callbacks. Moved out of <see cref="Drake"/>,
    /// which delegates to it; it reads the Drake's state through it.
    /// </summary>
    internal sealed class DecisionParking
    {
        private readonly Drake _drake;

        // Parking checks then writes; two escalations for one task (a Kobold's reflect and the monitor) must not both park it
        private readonly SemaphoreSlim _parkLock = new(1, 1);

        // Tasks whose decision is being applied, with how many callers apply one (TASK-353)
        private readonly Dictionary<string, int> _settling = new();

        internal DecisionParking(Drake drake) => _drake = drake;

        /// <summary>
        /// Marks the task's decision as being applied until disposed. It is resolved in the store while the task is still
        /// parked, for as long as a model is asked, and a reconcile meanwhile would apply it a second time (TASK-353).
        /// </summary>
        private Settling Settle(string taskId)
        {
            lock (_settling)
                _settling[taskId] = _settling.GetValueOrDefault(taskId) + 1;
            return new Settling(this, taskId);
        }

        private bool IsSettling(string taskId)
        {
            lock (_settling)
                return _settling.ContainsKey(taskId);
        }

        private sealed class Settling(DecisionParking parking, string taskId) : IDisposable
        {
            public void Dispose()
            {
                lock (parking._settling)
                {
                    if (--parking._settling[taskId] == 0)
                        parking._settling.Remove(taskId);
                }
            }
        }

        /// <summary>Whether the task waits on a decision nobody has answered yet.</summary>
        internal async Task<bool> HasOpenDecisionAsync(string taskId) =>
            _drake._pendingDecisions != null && await _drake._pendingDecisions.GetUnresolvedForTaskAsync(taskId) != null;

        /// <summary>
        /// Parks a task on a pending decision: the decision is stored first, as the source of truth, then the task
        /// moves to <see cref="TaskStatus.AwaitingHumanDecision"/>, its running Kobold's run is cancelled (unless
        /// <paramref name="cancelRun"/> is false: a question's run stops itself at its next turn boundary), and the
        /// decision card is raised. Returns false, changing nothing, when no decision store is configured (a non-SQL
        /// backend) or the task is already parked, so the caller keeps the automatic path; also for a finished or cancelled
        /// task, which waits on nobody (TASK-393). With <paramref name="replaceSettled"/>, a task still parked on a decision
        /// that is already settled moves to this one without returning to the queue between.
        /// </summary>
        internal async Task<bool> ParkTaskAsync(TaskRecord task, PendingDecision decision, bool cancelRun = true, bool replaceSettled = false)
        {
            if (_drake._pendingDecisions == null)
            {
                _drake._logger?.LogWarning("Cannot park task {TaskId}: no pending-decision store is configured", task.Id[..Math.Min(8, task.Id.Length)]);
                return false;
            }

            await _parkLock.WaitAsync();
            try
            {
                return await ParkTaskLockedAsync(task, decision, cancelRun, replaceSettled);
            }
            finally
            {
                _parkLock.Release();
            }
        }

        /// <summary>Runs a change that must not interleave with a park: a cancel written while one is stored would be lost (TASK-393).</summary>
        internal async Task<T> WhileNotParkingAsync<T>(Func<Task<T>> change)
        {
            await _parkLock.WaitAsync();
            try
            {
                return await change();
            }
            finally
            {
                _parkLock.Release();
            }
        }

        private async Task<bool> ParkTaskLockedAsync(TaskRecord task, PendingDecision decision, bool cancelRun, bool replaceSettled)
        {
            if (task.Status is TaskStatus.Done or TaskStatus.Cancelled)
            {
                _drake._logger?.LogInformation("Task {TaskId} not parked: it is {Status}", task.Id[..Math.Min(8, task.Id.Length)], task.Status);
                return false;
            }
            if (TaskLifecycle.IsParked(task.Status) && !(replaceSettled && !await HasOpenDecisionAsync(task.Id)))
            {
                _drake._logger?.LogWarning("Task {TaskId} is already parked", task.Id[..Math.Min(8, task.Id.Length)]);
                return false;
            }

            // Stored under this Drake's project, never the caller's: another project's Drakes would expire it
            decision.TaskId = task.Id;
            decision.ProjectId = _drake._projectId ?? task.ProjectId ?? "";
            try
            {
                await _drake._pendingDecisions!.CreateAsync(decision);
            }
            catch (DecisionTooLargeException ex)
            {
                // As with no store: the caller keeps its automatic path (TASK-167)
                _drake._logger?.LogError(ex, "Task {TaskId} not parked: its decision is too large to store", task.Id[..Math.Min(8, task.Id.Length)]);
                return false;
            }

            // A review or approval is verify (TASK-210): the work is done and waits on its sign-off
            await _drake.UpdateTaskWithWalAsync(task, TaskLifecycle.ParkedStatus(decision.Source), task.AssignedAgent);
            _drake._taskToKoboldMap.TryRemove(task.Id, out _);
            _drake.SaveTasksToFile();

            // Parked first, then cancelled: a run finishing meanwhile finds the task parked and cannot overwrite it.
            // A question defers the cancel to the run's next turn boundary (cancelRun: false), so the turn that asked
            // reaches the saved conversation.
            if (cancelRun)
                _drake.CancelRun(task.Id);

            RaiseDecisionCallback(_drake._onDecisionRequired, decision);
            _drake._logger?.LogInformation("Task {TaskId} parked on decision {DecisionId} ({Timeout})",
                task.Id[..Math.Min(8, task.Id.Length)], decision.Id[..8],
                decision.Timeout is { } t ? $"times out in {t}" : "no timeout");
            return true;
        }

        /// <summary>The question as the person sees it: with the note the levels it passed left (TASK-206) after its context.</summary>
        internal static AskHumanQuestion WithNote(AskHumanQuestion question, string? note) =>
            string.IsNullOrWhiteSpace(note)
                ? question
                : question with { Context = string.IsNullOrWhiteSpace(question.Context) ? note : $"{question.Context} {note}" };

        /// <summary>
        /// Makes this Drake's task statuses agree with the stored decisions, which win: a task with an unresolved
        /// decision is parked, and a parked task without one returns to Unassigned. Runs on every reload from the task
        /// file, whose saves are debounced and so can lag behind a park.
        /// </summary>
        internal async Task ReconcilePendingDecisionsAsync()
        {
            if (_drake._pendingDecisions == null || string.IsNullOrEmpty(_drake._projectId))
                return;

            Dictionary<string, TaskStatus> unresolved;
            try
            {
                unresolved = (await _drake._pendingDecisions.GetUnresolvedForProjectAsync(_drake._projectId))
                    .GroupBy(d => d.TaskId).ToDictionary(g => g.Key, g => TaskLifecycle.ParkedStatus(g.First().Source));
            }
            catch (Exception ex)
            {
                // The reload and orphan recovery go on without it; the next cycle tries again
                _drake._logger?.LogWarning(ex, "Could not read pending decisions for {ProjectId}", _drake._projectId);
                return;
            }

            var changed = false;
            foreach (var task in _drake._taskTracker.GetAllTasks())
            {
                var shouldBeParked = unresolved.TryGetValue(task.Id, out var parkedAs);
                if (shouldBeParked && task.Status is TaskStatus.Done or TaskStatus.Failed)
                {
                    _drake._logger?.LogWarning("Task {TaskId} is {Status} but has an unresolved decision; left as it is",
                        task.Id[..Math.Min(8, task.Id.Length)], task.Status);
                }
                else if (shouldBeParked && task.Status != parkedAs)
                {
                    // Answered since the decisions were read: parked again, it would be applied again (TASK-353)
                    if (IsSettling(task.Id) || !await HasOpenDecisionAsync(task.Id))
                        continue;
                    // Parked as its decision says: a review in verify (TASK-210; also moves a review parked before it)
                    await _drake.UpdateTaskWithWalAsync(task, parkedAs, task.AssignedAgent);
                    _drake._taskToKoboldMap.TryRemove(task.Id, out _);
                    changed = true;
                }
                // A task waiting for another proposal (TASK-260) has no open decision only until the new card is raised
                else if (!shouldBeParked && TaskLifecycle.IsParked(task.Status) && !_drake._router.IsReproposing(task.Id)
                         && !IsSettling(task.Id))
                {
                    // Answered while no Drake held the task: "Handle it automatically" still runs its automatic route,
                    // and a review is applied rather than rerun
                    var answered = await LatestResolvedAsync(task.Id);
                    if (answered is { Source: PendingDecisionSource.Approval, ResolutionKind: PendingDecisionResolution.Answered })
                    {
                        await _drake._gate.ApplyReviewAsync(task, answered);
                        changed = true;
                        continue;
                    }
                    // A budget card is answered as its Drake would (TASK-317): instructions clear the count and rerun the
                    // task, "Handle it automatically" fails it for good. Unparked generically, it went straight back to
                    // a card on its next attempt
                    if (answered is { ResolutionKind: PendingDecisionResolution.Answered } && Drake.IsAttemptBudgetCard(answered))
                    {
                        await _drake._router.AnswerAttemptBudgetAsync(task, answered.Resolution ?? "");
                        changed = true;
                        continue;
                    }
                    if (answered is { ResolutionKind: PendingDecisionResolution.Answered }
                        && answered.Resolution == PendingDecisionNotification.HandleAutomatically)
                        await RunAutomaticRouteAsync(answered);
                    await UnparkSettledAsync(task);
                    changed = true;
                }
            }

            if (changed)
                _drake.SaveTasksToFile();
        }

        /// <summary>
        /// Falls back on every decision of this Drake's tasks whose timeout passed by <paramref name="now"/>
        /// (FEATURE-027 D4): the decision is recorded as timed out, an escalation behind it goes through the automatic
        /// path it was parked instead of while the task is still parked (so no Kobold picks it up meanwhile), and the
        /// task then returns to Unassigned to resume from its saved plan. Returns how many expired.
        /// </summary>
        internal async Task<int> ExpirePendingDecisionsAsync(DateTime now)
        {
            if (_drake._pendingDecisions == null || string.IsNullOrEmpty(_drake._projectId))
                return 0;

            var expired = 0;
            foreach (var decision in await _drake._pendingDecisions.GetExpiredAsync(now))
            {
                // One Drake per area: a decision belongs to the Drake whose tracker holds its task
                var task = _drake._taskTracker.GetTaskById(decision.TaskId);
                if (decision.ProjectId != _drake._projectId || task == null)
                    continue;
                using var settling = Settle(task.Id);
                if (!await _drake._pendingDecisions.ResolveAsync(decision.Id, PendingDecisionResolution.TimedOut, null, now))
                    continue;

                expired++;
                _drake._logger?.LogInformation("Decision {DecisionId} for task {TaskId} timed out; falling back",
                    decision.Id[..8], decision.TaskId[..Math.Min(8, decision.TaskId.Length)]);

                // A proposed change's card times out into the change itself (TASK-255)
                if (decision.Source == PendingDecisionSource.Proposal
                    && ChangeProposal.Of(decision) is { } proposal && decision.Escalation is { } proposed)
                {
                    await UnparkAsync(task);
                    await _drake._router.ApplyProposalAsync(task, proposed, proposal, timedOut: true);
                }
                else
                {
                    await RunAutomaticRouteAsync(decision);
                    await UnparkSettledAsync(task);
                }
                decision.ResolutionKind = PendingDecisionResolution.TimedOut;
                decision.ResolvedAt = now;
                RaiseDecisionCallback(_drake._onDecisionResolved, decision);
            }

            return expired;
        }

        /// <summary>
        /// A person answers a pending decision (TASK-020). "Handle it automatically" on an escalation runs its automatic
        /// route, as a timeout would; any other answer is recorded for the agent (TASK-022) and the task resumes from its
        /// saved plan. Otherwise: <see cref="DecisionAnswerResult.NotFound"/> for an unknown decision or one of another
        /// project or area, <see cref="DecisionAnswerResult.AlreadyResolved"/> when answered or timed out, and
        /// <see cref="DecisionAnswerResult.InvalidAnswer"/> for an answer its question does not accept (left open).
        /// </summary>
        internal async Task<DecisionAnswerResult> ResolvePendingDecisionAsync(string decisionId, string answer)
        {
            if (_drake._pendingDecisions == null)
                return DecisionAnswerResult.NotFound;

            var decision = await _drake._pendingDecisions.GetByIdAsync(decisionId);
            if (decision == null || decision.ProjectId != _drake._projectId)
                return DecisionAnswerResult.NotFound;
            var task = _drake._taskTracker.GetTaskById(decision.TaskId);
            if (task == null)
                return DecisionAnswerResult.NotFound;
            if (decision.IsResolved)
                return DecisionAnswerResult.AlreadyResolved;
            if (!PendingDecisionNotification.AcceptsAnswer(decision, answer, out answer))
                return DecisionAnswerResult.InvalidAnswer;

            var at = DateTime.UtcNow;
            using var settling = Settle(task.Id);
            if (!await _drake._pendingDecisions.ResolveAsync(decision.Id, PendingDecisionResolution.Answered, answer, at))
                return DecisionAnswerResult.AlreadyResolved;
            decision.Resolution = answer;
            decision.ResolutionKind = PendingDecisionResolution.Answered;
            decision.ResolvedAt = at;

            if (decision.Source == PendingDecisionSource.Approval)
            {
                await _drake._gate.ApplyReviewAsync(task, decision);
                RaiseDecisionCallback(_drake._onDecisionResolved, decision);
                return DecisionAnswerResult.Resolved;
            }

            // A proposed change: apply it, reject it, or have another proposed (TASK-255)
            if (decision.Source == PendingDecisionSource.Proposal)
            {
                await _drake._router.AnswerProposalAsync(task, decision, answer);
                RaiseDecisionCallback(_drake._onDecisionResolved, decision);
                return DecisionAnswerResult.Resolved;
            }

            // A task that used its automatic attempts: a person lets it run again or stops it (TASK-288)
            if (Drake.IsAttemptBudgetCard(decision))
            {
                await _drake._router.AnswerAttemptBudgetAsync(task, answer);
                RaiseDecisionCallback(_drake._onDecisionResolved, decision);
                return DecisionAnswerResult.Resolved;
            }

            if (answer == PendingDecisionNotification.HandleAutomatically && decision.Escalation != null)
            {
                await RunAutomaticRouteAsync(decision);
            }
            else
            {
                if (decision.Escalation is { } alert)
                {
                    alert.Status = EscalationStatus.Resolved;
                    alert.Resolution = $"Human: {answer}";
                    alert.ResolvedAt = at;
                }
                await RecordAnswerOnPlanAsync(decision, answer);
            }

            await UnparkSettledAsync(task);
            // A wrong-type escalation answered with an agent type runs as that type (TASK-258)
            if (answer != PendingDecisionNotification.HandleAutomatically)
                await _drake._router.ApplyChosenAgentTypeAsync(task, decision, answer);
            RaiseDecisionCallback(_drake._onDecisionResolved, decision);
            _drake._logger?.LogInformation("Decision {DecisionId} for task {TaskId} answered",
                decision.Id[..8], decision.TaskId[..Math.Min(8, decision.TaskId.Length)]);
            return DecisionAnswerResult.Resolved;
        }

        /// <summary>
        /// A Kobold asks a person (TASK-021, FEATURE-028): parks the task on the question, leaving the run to stop at its
        /// next turn boundary. Refused when the project's policy disallows asking, the task has reached its question
        /// cap (every question it ever asked counts), there is no decision store, or the task is already parked. A
        /// failing policy is read as allow, no cap. Cancelled with the run, whose task may be cancelled (TASK-393). A question has no timeout until TASK-023 supplies one.
        /// </summary>
        internal async Task<AskHumanOutcome> AskHumanAsync(TaskRecord task, AskHumanQuestion question,
            CancellationToken cancellationToken = default)
        {
            if (_drake._pendingDecisions == null)
                return new AskHumanOutcome(false, null, "asking a person is not available on this server");

            AskHumanLimits limits;
            try
            {
                limits = _drake._askHumanPolicy.For(_drake._projectId ?? task.ProjectId ?? "");
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Ask-human policy failed for {ProjectId}; allowing", _drake._projectId);
                limits = new AskHumanLimits();
            }

            if (!limits.Allow)
                return new AskHumanOutcome(false, null, "this project does not let agents ask");
            if (limits.MaxQuestionsPerTask is { } cap
                && await _drake._pendingDecisions.CountForTaskAsync(task.Id, PendingDecisionSource.AskHuman) >= cap)
                return new AskHumanOutcome(false, null, $"the question limit for this task ({cap}) is reached");

            if (_drake.IsTaskParked(task.Id))
                return new AskHumanOutcome(false, null, "the task is already waiting on a person");

            // The question climbs the hierarchy first (TASK-202, D23); only one no level answers parks the task for a person
            var projectId = _drake._projectId ?? task.ProjectId ?? "";
            var chainQuestion = new ChainQuestion(projectId, task.Id, QuestionLevel.Worker, question);
            var outcome = await _drake.QuestionChain.AskAsync(chainQuestion, cancellationToken);
            var decision = new PendingDecision
            {
                Disposition = EscalationDisposition.HumanDecisionRequired,
                Source = PendingDecisionSource.AskHuman,
                Question = WithNote(question, outcome.PersonNote).ToJson(),
                Path = outcome.Path.ToList()
            };

            if (!outcome.ReachesPerson)
            {
                // Answered on the way: recorded answered, the task keeps running, and the levels below the answerer hear it
                decision.ProjectId = projectId;
                decision.TaskId = task.Id;
                decision.Resolution = outcome.Answer!.Answer;
                decision.ResolutionKind = PendingDecisionResolution.Answered;
                decision.ResolvedAt = DateTime.UtcNow;
                // Recorded as the agent's, with its reason, and offered to the person to keep or overturn (TASK-208, D21)
                decision.AnsweredBy = outcome.AnsweredBy;
                decision.AnswerReason = outcome.Answer.Reason;
                decision.AgentAnswer = outcome.Answer.Answer;
                await _drake._pendingDecisions.CreateAsync(decision);
                RaiseDecisionCallback(_drake._onDecisionRequired, decision);
                await _drake.QuestionChain.DeliverAnswerAsync(chainQuestion, outcome.Path, decision.Resolution, outcome.AnsweredBy);
                _drake._logger?.LogInformation("ask_human for task {TaskId} answered by the {Level} level: {Reason}",
                    task.Id, outcome.AnsweredBy, outcome.Answer.Reason);
                return new AskHumanOutcome(false, decision.Id, null, decision.Resolution, outcome.AnsweredBy);
            }

            // The project's decision gate may give a question a timeout (TASK-023): unanswered, the Kobold hears "timed out"
            decision.Timeout = limits.Timeout;
            return await ParkTaskAsync(task, decision, cancelRun: false)
                ? new AskHumanOutcome(true, decision.Id, null)
                : new AskHumanOutcome(false, null, "the task is already waiting on a person");
        }

        /// <summary>
        /// The person overturned an agent's answer to one of this Drake's tasks (TASK-208, FEATURE-078 D21): the task's
        /// plan is revised through the WrongApproach route with their answer, finished steps kept. A task a Kobold is
        /// running keeps running on its revised plan; any other task (Done included) reopens to the queue, and its Kobold
        /// hears the person's answer as overriding the agent's. A parked task stays parked, and a cancelled one
        /// cancelled (TASK-393). False when this Drake does not hold the task.
        /// </summary>
        internal async Task<bool> ApplyOverturnAsync(PendingDecision decision)
        {
            var task = _drake._taskTracker.GetTaskById(decision.TaskId);
            if (task == null)
                return false;
            if (task.Status == TaskStatus.Cancelled)
                return true; // the person's answer is recorded; nothing runs again

            var running = _drake._runCancellations.ContainsKey(task.Id);
            if (!running && !_drake.IsTaskParked(task.Id) && task.Status != TaskStatus.Unassigned)
            {
                var previous = task.Status;
                await _drake.UpdateTaskWithWalAsync(task, TaskStatus.Unassigned, task.AssignedAgent);
                await _drake.SaveTasksToFileAsync();
                _drake.PublishStatusChange(task, previous, $"A person overturned an agent's answer: {decision.Resolution}");
            }
            await RevisePlanForOverturnAsync(task, decision);
            _drake._logger?.LogInformation("Task {TaskId} reopened: a person overturned the {Level} level's answer to decision {DecisionId}",
                task.Id[..Math.Min(8, task.Id.Length)], decision.AnsweredBy, decision.Id[..8]);
            return true;
        }

        /// <summary>Revises the task's plan for each overturned answer not yet revised for (TASK-208).</summary>
        internal async Task ReviseOverturnedPlansAsync(TaskRecord task)
        {
            if (_drake._pendingDecisions == null)
                return;
            try
            {
                foreach (var decision in await _drake._pendingDecisions.GetOverturnedUnrevisedForTaskAsync(task.Id))
                    await RevisePlanForOverturnAsync(task, decision);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Could not revise the plan of task {TaskId} for an overturned answer", task.Id);
            }
        }

        private async Task RevisePlanForOverturnAsync(TaskRecord task, PendingDecision decision)
        {
            var question = PendingDecisionNotification.QuestionText(decision);
            var alert = new EscalationAlert
            {
                ProjectId = _drake._projectId ?? task.ProjectId ?? "",
                TaskId = task.Id,
                AgentType = task.AssignedAgent,
                WorkerId = _drake.GetKoboldForTask(task.Id)?.Id.ToString() ?? "",
                Type = EscalationType.WrongApproach,
                Summary = $"A person overturned the answer to \"{question}\": it was \"{decision.AgentAnswer}\" " +
                          $"({AgentAnswerReview.LevelName(decision.AnsweredBy ?? QuestionLevel.Person)}), it is now " +
                          $"\"{decision.Resolution}\". Revise the remaining steps to follow the person's answer, and add " +
                          "steps to redo finished work that relied on the old one."
            };
            try
            {
                await _drake._router.HandleEscalationAsync(alert, EscalationDisposition.AutoResolve);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Could not revise the plan of task {TaskId} for an overturned answer",
                    task.Id[..Math.Min(8, task.Id.Length)]);
            }
            await _drake._pendingDecisions!.MarkRevisedAsync(decision.Id, DateTime.UtcNow);
        }

        /// <summary>Runs a parked escalation's automatic route while its task is still parked, so no Kobold takes it meanwhile.</summary>
        private async Task RunAutomaticRouteAsync(PendingDecision decision)
        {
            if (decision.Escalation is not { } alert)
                return;

            alert.Status = EscalationStatus.Pending;
            try
            {
                await _drake._router.HandleEscalationAsync(alert, EscalationDisposition.AutoResolve);
                await _drake._pendingDecisions!.RecordEscalationOutcomeAsync(decision.Id, alert);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogError(ex, "Automatic route failed for decision {DecisionId}", decision.Id[..8]);
            }
        }

        /// <summary>
        /// The task's answered and timed-out decisions, oldest first, for the Kobold to hear on resume (TASK-022), after
        /// what a person wrote for the tasks it depends on, directly or through others and in any area (TASK-175,
        /// FEATURE-028 D8), so a dependent never asks a person what they already answered. Empty without a store. Null
        /// when the store cannot be read: a run without a person's answer would guess or ask again, so the caller holds
        /// the task for a later cycle instead.
        /// </summary>
        internal async Task<IReadOnlyList<HumanAnswer>?> LoadHumanAnswersAsync(string taskId)
        {
            if (_drake._pendingDecisions == null)
                return Array.Empty<HumanAnswer>();
            try
            {
                var inherited = new List<(DateTime At, HumanAnswer Answer)>();
                foreach (var ancestor in TasksDependedOn(taskId))
                {
                    foreach (var decision in await _drake._pendingDecisions.GetResolvedForTaskAsync(ancestor.Id))
                    {
                        if (HumanAnswer.CarriesPersonsWords(decision))
                            inherited.Add((decision.ResolvedAt ?? decision.CreatedAt, HumanAnswer.From(decision, Drake.TaskLabel(ancestor))));
                    }
                }
                if (inherited.Count > 0)
                    _drake._logger?.LogInformation("Task {TaskId} hears {Count} answer(s) a person gave the tasks it depends on: decision(s) {Decisions}",
                        taskId, inherited.Count, string.Join(", ", inherited.Select(i => i.Answer.DecisionId[..8])));
                var own = (await _drake._pendingDecisions.GetResolvedForTaskAsync(taskId)).AsEnumerable().Reverse().Select(d => HumanAnswer.From(d));
                return inherited.OrderBy(i => i.At).Select(i => i.Answer).Concat(own).ToList();
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Could not read the answered decisions of task {TaskId}; not summoning a Kobold for it", taskId);
                return null;
            }
        }

        /// <summary>
        /// Every task <paramref name="taskId"/> depends on, directly or through others, across the project's areas. A
        /// dependency names a task by the bracketed id in its text, as the readiness check reads it.
        /// </summary>
        private List<TaskRecord> TasksDependedOn(string taskId)
        {
            var own = _drake._taskTracker.GetAllTasks();
            var task = own.FirstOrDefault(t => t.Id == taskId);
            if (task == null || DependenciesOf(task).Count == 0)
                return new List<TaskRecord>();

            var all = own.Concat(_drake.LoadTasksFromOtherAreas()).ToList();
            var found = new List<TaskRecord>();
            var seen = new HashSet<string> { taskId };
            var pending = new Queue<TaskRecord>([task]);
            while (pending.Count > 0)
            {
                foreach (var dep in DependenciesOf(pending.Dequeue()))
                {
                    foreach (var match in all.Where(t => TaskTags.Is(t.Task, dep)))
                    {
                        if (!seen.Add(match.Id))
                            continue;
                        found.Add(match);
                        pending.Enqueue(match);
                    }
                }
            }
            return found;
        }

        private static List<string> DependenciesOf(TaskRecord task) =>
            task.Dependencies.Count > 0 ? task.Dependencies : Drake.ParseDependenciesFromDescription(task.Task);

        /// <summary>Returns a still-parked task to the queue; the automatic route may already have moved it on.</summary>
        internal async Task UnparkAsync(TaskRecord task)
        {
            if (!TaskLifecycle.IsParked(task.Status))
                return;
            await _drake.UpdateTaskWithWalAsync(task, TaskStatus.Unassigned, task.AssignedAgent);
            _drake.SaveTasksToFile();
        }

        /// <summary>Unparks a task whose decision was applied, unless another decision holds it by now (TASK-353).</summary>
        private async Task UnparkSettledAsync(TaskRecord task)
        {
            if (TaskLifecycle.IsParked(task.Status) && !await HasOpenDecisionAsync(task.Id))
                await UnparkAsync(task);
        }

        private async Task<PendingDecision?> LatestResolvedAsync(string taskId)
        {
            try
            {
                return (await _drake._pendingDecisions!.GetResolvedForTaskAsync(taskId)).FirstOrDefault();
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Could not read the answered decisions of task {TaskId}", taskId);
                return null;
            }
        }

        private async Task RecordAnswerOnPlanAsync(PendingDecision decision, string answer)
        {
            if (_drake._planService == null)
                return;
            try
            {
                var plan = await _drake._planService.LoadPlanAsync(decision.ProjectId, decision.TaskId);
                if (plan == null)
                    return;
                plan.AddLogEntry($"Human decision: {answer}");
                await _drake._planService.SavePlanAsync(plan);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Could not record the answer on the plan of task {TaskId}", decision.TaskId);
            }
        }

        internal void RaiseDecisionCallback(Action<string, PendingDecision>? callback, PendingDecision decision)
        {
            if (callback == null)
                return;
            try
            {
                var projectName = _drake._projectRepository?.GetById(_drake._projectId ?? "")?.Name ?? _drake._projectId ?? "unknown";
                callback(projectName, decision);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Decision notification failed for {DecisionId}", decision.Id[..8]);
            }
        }
    }
}
