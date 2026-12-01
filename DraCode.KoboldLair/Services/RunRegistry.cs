using System.Collections.Concurrent;
using System.Threading.Channels;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Models.Agents;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// In-memory directory of Kobold runs, keyed by <c>runId</c>, that survives run completion so a
    /// poll-based client can ask "is it done?" after the fact (TASK-044). The <see cref="RunEvents"/>
    /// is live-only — it drops events with no subscriber and forgets a run on <c>CompleteRun</c> — so this
    /// registry attaches a persistent per-run subscriber at <see cref="Register"/> time (before the run starts)
    /// and folds the event stream down to a single queryable <see cref="RunRecord"/>. Both transports register
    /// here (the <c>/kobold</c> WebSocket and the <c>POST /api/v1/runs</c> REST endpoint) — one run engine,
    /// one status store — and TASK-045's SSE / TASK-046's agents view read from it.
    /// </summary>
    public sealed class RunRegistry
    {
        /// <summary>Coarse, transport-facing run state (the REST <c>status</c> field).</summary>
        /// <remarks>Stored as its number (TASK-185): append new states, never renumber.</remarks>
        public enum RunState { Pending = 0, Running = 1, Completed = 2, Failed = 3 }

        /// <summary>A single run's metadata + latest folded status. Mutated in place by the reader loop.</summary>
        public sealed class RunRecord
        {
            public required Guid RunId { get; init; }
            /// <summary>Owning caller (JWT <c>sub</c>); null when started without an identity. Gate reads on this.</summary>
            public string? Owner { get; init; }
            public required string Mode { get; init; }
            /// <summary>The project a project-mode run works in; null for an ad-hoc run (TASK-155).</summary>
            public string? ProjectId { get; init; }
            /// <summary>The task a project-mode run executes.</summary>
            public string? TaskId { get; init; }
            /// <summary>An ad-hoc run's request, its first line and at most <see cref="PromptLength"/> characters.</summary>
            public string? Prompt { get; init; }
            public required DateTime StartedAt { get; init; }
            public RunState State { get; set; } = RunState.Pending;
            public DateTime? CompletedAt { get; set; }
            public int CompletedSteps { get; set; }
            public int TotalSteps { get; set; }
            public string? Summary { get; set; }

            public bool IsTerminal => State is RunState.Completed or RunState.Failed;

            /// <summary>A consistent point-in-time copy (taken under the registry lock).</summary>
            internal RunRecord Snapshot() => new()
            {
                RunId = RunId, Owner = Owner, Mode = Mode, ProjectId = ProjectId, TaskId = TaskId, Prompt = Prompt, StartedAt = StartedAt,
                State = State, CompletedAt = CompletedAt,
                CompletedSteps = CompletedSteps, TotalSteps = TotalSteps, Summary = Summary
            };
        }

        /// <summary>The mode of a run the pipeline started (a Kobold Drake summoned), as opposed to a transport's.</summary>
        public const string PipelineMode = "pipeline";

        /// <summary>How much of an ad-hoc run's request a record keeps for listing.</summary>
        public const int PromptLength = 200;

        /// <summary>The reason a run reads Failed when the server restarted while it was in flight (TASK-185).</summary>
        public const string RestartedSummary = "server restarted";

        private readonly RunEvents _events;
        private readonly int _maxRuns;
        private readonly ConcurrentDictionary<Guid, RunRecord> _runs = new();
        /// <summary>Guards multi-field reads/writes of a <see cref="RunRecord"/> so callers never see a torn set.</summary>
        private readonly object _gate = new();
        /// <summary>Serializes adopting a run nobody registered, so a run offered twice is registered once.</summary>
        private readonly object _adoptGate = new();

        private readonly IRunStore? _store;
        private readonly ILogger? _logger;
        /// <summary>The store's writes, in the order the records changed, done one at a time off the event fold.</summary>
        private readonly Channel<Func<Task>>? _writes;

        /// <param name="store">Where records are kept across a restart (TASK-185); null keeps them in memory only.</param>
        public RunRegistry(RunEvents events, int maxRuns = 1000, IRunStore? store = null, ILogger? logger = null)
        {
            _events = events;
            _maxRuns = maxRuns;
            _store = store;
            _logger = logger;
            if (store != null)
            {
                _writes = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
                _ = Task.Run(WriteAllAsync);
            }
        }

        /// <summary>
        /// Loads the stored runs (TASK-185), the newest up to the cap; older ones are deleted. A run stored Pending or
        /// Running has no Kobold behind it any more, so it reads <see cref="RunState.Failed"/> with
        /// <see cref="RestartedSummary"/>, stored too. Call once at startup, before runs start.
        /// </summary>
        public async Task LoadAsync()
        {
            if (_store == null) return;
            var stored = (await _store.LoadAllAsync()).OrderByDescending(r => r.StartedAt).ToList();
            var now = DateTime.UtcNow;
            foreach (var run in stored.Take(_maxRuns))
            {
                if (!run.IsTerminal)
                {
                    run.State = RunState.Failed;
                    run.Summary = RestartedSummary;
                    run.CompletedAt = now;
                    Save(run.Snapshot());
                }
                _runs.TryAdd(run.RunId, run);
            }
            foreach (var old in stored.Skip(_maxRuns))
                Delete(old.RunId);
            await FlushAsync();
        }

        /// <summary>Completes once every record change made so far is in the store.</summary>
        public Task FlushAsync()
        {
            if (_writes == null) return Task.CompletedTask;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_writes.Writer.TryWrite(() => { done.TrySetResult(); return Task.CompletedTask; }))
                done.TrySetResult();
            return done.Task;
        }

        private void Save(RunRecord snapshot) => _writes?.Writer.TryWrite(() => _store!.UpsertAsync(snapshot));

        private void Delete(Guid runId) => _writes?.Writer.TryWrite(() => _store!.DeleteAsync(runId));

        private async Task WriteAllAsync()
        {
            await foreach (var write in _writes!.Reader.ReadAllAsync())
            {
                try { await write(); }
                catch (Exception ex) { _logger?.LogWarning(ex, "Could not store a run record"); }
            }
        }

        /// <summary>Whether a fold changed anything a record shows (and so stores).</summary>
        private static bool Changed(RunRecord before, RunRecord after) =>
            before.State != after.State || before.CompletedAt != after.CompletedAt
            || before.CompletedSteps != after.CompletedSteps || before.TotalSteps != after.TotalSteps
            || before.Summary != after.Summary;

        /// <summary>
        /// Records a new run as <see cref="RunState.Pending"/> and subscribes to its event stream so the
        /// record tracks status to completion. MUST be called before the run starts (the event source has no
        /// replay), mirroring the WS endpoint's subscribe-before-start contract. Returns the live record.
        /// </summary>
        public RunRecord Register(Guid runId, string? owner, string mode,
            string? projectId = null, string? taskId = null, string? prompt = null)
        {
            var record = new RunRecord
            {
                RunId = runId,
                Owner = owner,
                Mode = mode,
                ProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId,
                TaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId,
                Prompt = Shorten(prompt),
                StartedAt = DateTime.UtcNow
            };
            _runs[runId] = record;
            lock (_gate) Save(record.Snapshot());
            PruneIfNeeded();

            var subscription = _events.Subscribe(runId, out var reader);
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var evt in reader.ReadAllAsync())
                        lock (_gate)
                        {
                            var before = record.Snapshot();
                            Apply(record, evt);
                            if (Changed(before, record)) Save(record.Snapshot());
                        }
                }
                catch { /* reader faulted/cancelled — leave the last known state */ }
                finally { subscription.Dispose(); }
            });

            return record;
        }

        private static string? Shorten(string? prompt)
        {
            var line = prompt?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
            if (string.IsNullOrEmpty(line)) return null;
            return line.Length <= PromptLength ? line : line[..PromptLength] + "…";
        }

        /// <summary>
        /// Registers every run nobody else registered — the pipeline's own Kobolds (TASK-184) — when it starts, as a
        /// <see cref="PipelineMode"/> run with its project and task from the event and the project's owner, so such
        /// runs are listed and owner-scoped like any other. Transports register their runs first and are untouched.
        /// </summary>
        public void TrackUnregisteredRuns(Func<string?, string?> ownerOfProject)
        {
            _events.RunStartedUnwatched = started =>
            {
                // Two first publishes of one run may both offer it (TASK-131): adopt it once
                lock (_adoptGate)
                {
                    if (_runs.ContainsKey(started.RunId)) return;
                    Register(started.RunId, ownerOfProject(started.ProjectId), PipelineMode, started.ProjectId, started.TaskId);
                }
            };
        }

        /// <summary>Folds one run event into the record's state. Terminal is monotonic — once a run has
        /// completed/failed, later (out-of-order or duplicate) events can't resurrect or flip it.</summary>
        private static void Apply(RunRecord record, KoboldRunEvent evt)
        {
            if (record.IsTerminal) return;
            switch (evt)
            {
                case RunCompletedEvent c:
                    record.State = c.FinalStatus == KoboldStatus.Done ? RunState.Completed : RunState.Failed;
                    record.CompletedSteps = c.CompletedSteps;
                    record.TotalSteps = c.TotalSteps;
                    record.Summary = c.FinalStatus.ToString();
                    record.CompletedAt = DateTime.UtcNow;
                    break;
                case RunErrorEvent e:
                    record.State = RunState.Failed;
                    record.Summary = e.Message;
                    record.CompletedAt = DateTime.UtcNow;
                    break;
                case PlanStepUpdatedEvent p:
                    record.State = RunState.Running;
                    record.CompletedSteps = p.CompletedSteps;
                    record.TotalSteps = p.TotalSteps;
                    break;
                default:
                    // tool-call / reflection / anything else → the run is alive (terminal already returned above)
                    record.State = RunState.Running;
                    break;
            }
        }

        /// <summary>
        /// Marks a run failed when its start threw before the Kobold could emit any event (so no terminal
        /// event / <c>CompleteRun</c> is coming). Also completes the run on the event source to release the
        /// registry's reader. No-op if the run already reached a terminal state.
        /// </summary>
        public void Fail(Guid runId, string message)
        {
            if (_runs.TryGetValue(runId, out var record))
            {
                lock (_gate)
                {
                    if (!record.IsTerminal)
                    {
                        record.State = RunState.Failed;
                        record.Summary = message;
                        record.CompletedAt = DateTime.UtcNow;
                        Save(record.Snapshot());
                    }
                }
            }
            _events.CompleteRun(runId);
        }

        /// <summary>A consistent snapshot of the run, or null if unknown.</summary>
        public RunRecord? Get(Guid runId)
        {
            if (!_runs.TryGetValue(runId, out var r)) return null;
            lock (_gate) return r.Snapshot();
        }

        /// <summary>Consistent snapshots of all runs owned by <paramref name="owner"/> (null matches null-owner runs).</summary>
        public IReadOnlyList<RunRecord> ListByOwner(string? owner)
        {
            lock (_gate)
                return _runs.Values.Where(r => r.Owner == owner)
                    .OrderByDescending(r => r.StartedAt).Select(r => r.Snapshot()).ToList();
        }

        /// <summary>Consistent snapshots of all runs (admin view).</summary>
        public IReadOnlyList<RunRecord> List()
        {
            lock (_gate)
                return _runs.Values.OrderByDescending(r => r.StartedAt).Select(r => r.Snapshot()).ToList();
        }

        /// <summary>Bounds memory: when over capacity, evict the oldest terminal runs first.</summary>
        private void PruneIfNeeded()
        {
            if (_runs.Count <= _maxRuns) return;
            lock (_gate)
            {
                foreach (var stale in _runs.Values
                             .Where(r => r.IsTerminal)
                             .OrderBy(r => r.CompletedAt ?? r.StartedAt)
                             .Take(_runs.Count - _maxRuns))
                {
                    _runs.TryRemove(stale.RunId, out _);
                    Delete(stale.RunId);
                }
            }
        }
    }
}
