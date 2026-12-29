using System.Collections.Concurrent;
using System.Text.Json;
using Birko.AI.Orchestration.Models;
using Birko.Data.SQL.Repositories;
using DraCode.KoboldLair.Data.Entities;
using DraCode.KoboldLair.Models.Tasks;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Data.Repositories.Sql
{
    /// <summary>
    /// SQL-backed store of the decisions parked tasks wait on (TASK-019) — the source of truth for which tasks are
    /// parked, so a parked task survives a restart.
    /// </summary>
    public class SqlPendingDecisionRepository
    {
        private readonly StoreRepository<PendingDecisionEntity> _repository;
        private readonly ILogger<SqlPendingDecisionRepository>? _logger;
        private readonly SemaphoreSlim _resolveLock;

        // One lock per database file, shared by every instance on it: resolving reads then writes, and an answer
        // racing a timeout must not both win (the repository exposes no conditional update)
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> ResolveLocks = new(StringComparer.OrdinalIgnoreCase);

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };

        /// <summary>On the SQLite file at <paramref name="dbPath"/> (tests, and the default database).</summary>
        public SqlPendingDecisionRepository(string dbPath, ILogger<SqlPendingDecisionRepository>? logger = null)
            : this(DataStores.SqLite(dbPath), logger)
        {
        }

        /// <summary>On the configured backend (TASK-200).</summary>
        public SqlPendingDecisionRepository(Birko.Data.Stores.IStoreFactory factory, ILogger<SqlPendingDecisionRepository>? logger = null)
        {
            _repository = new StoreRepository<PendingDecisionEntity>(factory);
            _logger = logger;
            // One database, one lock: the backend and its settings name it (one SQLite file, one PostgreSQL database)
            _resolveLock = ResolveLocks.GetOrAdd($"{factory.Backend}:{factory.Settings.GetId()}", _ => new SemaphoreSlim(1, 1));
        }

        public async Task InitializeAsync()
        {
            await _repository.CreateSchemaAsync();
            // CreateSchemaAsync never alters an existing table: add the columns it lacks (PathJson, TASK-201; review, TASK-208)
            try
            {
                if (_repository.Connector is not { } connector)
                    return; // a non-SQL backend has no fixed columns to repair (TASK-200)
                foreach (var drift in connector.EnsureColumns(typeof(PendingDecisionEntity)))
                    _logger?.LogInformation("Added missing column {Table}.{Column} ({Type})", drift.Table, drift.Column, drift.Declared);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Could not add missing pending_decisions columns");
            }
            await EnsureIndexesAsync();
            _logger?.LogInformation("SQLite pending-decision repository initialized");
        }

        /// <summary>A decision's payloads (question, escalation, proposal) may hold this much in all (TASK-167).</summary>
        public const int MaxPayloadBytes = 256 * 1024;

        private const string ByDecision = "ix_pending_decisions_decision";
        private const string ByTask = "ix_pending_decisions_task";
        private const string ByProjectResolution = "ix_pending_decisions_project_resolution";
        private const string OpenByTimeout = "ix_pending_decisions_open_timeout";

        /// <summary>The lookups' indexes (TASK-167): by id, by task, by project and state, and open ones by timeout.</summary>
        public static readonly IReadOnlyList<string> IndexNames = [ByDecision, ByTask, ByProjectResolution, OpenByTimeout];

        private async Task EnsureIndexesAsync()
        {
            Birko.Data.Patterns.IndexManagement.IndexDefinition Index(string name, params string[] fields) => new()
            {
                Name = name,
                Fields = fields.Select(Birko.Data.Patterns.IndexManagement.IndexField.Ascending).ToList(),
            };
            var timeout = Index(OpenByTimeout, nameof(PendingDecisionEntity.TimeoutAt));
            timeout.WhereNull = [nameof(PendingDecisionEntity.ResolutionKind)];
            try
            {
                foreach (var failure in await _repository.EnsureIndexesAsync(
                [
                    Index(ByDecision, nameof(PendingDecisionEntity.DecisionId)),
                    Index(ByTask, nameof(PendingDecisionEntity.TaskId)),
                    Index(ByProjectResolution, nameof(PendingDecisionEntity.ProjectId), nameof(PendingDecisionEntity.ResolutionKind)),
                    timeout,
                ]))
                    _logger?.LogWarning(failure.Error, "Could not create the pending_decisions index {Index}", failure.IndexName);
            }
            catch (Exception ex)
            {
                // Lookups still work without it, only slower (rule: degrade and report)
                _logger?.LogWarning(ex, "Could not ensure the pending_decisions indexes");
            }
        }

        /// <summary>
        /// Removes every decision of a project, open or resolved (TASK-167): they are kept for the project's life, since
        /// Kobolds hear a task's past answers on every run and dependent tasks inherit them, and go with it. Returns how
        /// many were removed. With <paramref name="ofTasksOnly"/> (a reset, TASK-375) those about the whole project stay: the
        /// person's answers to the analysis' questions, which the next analysis hears.
        /// </summary>
        public async Task<int> DeleteForProjectAsync(string projectId, bool ofTasksOnly = false)
        {
            var entities = await _repository.ReadAsync(
                filter: e => e.ProjectId == projectId, orderBy: null, limit: null, offset: null);
            var removed = 0;
            foreach (var entity in entities.Where(e => !ofTasksOnly || !string.IsNullOrEmpty(e.TaskId)))
            {
                await _repository.DeleteAsync(entity);
                removed++;
            }
            return removed;
        }

        public async Task CreateAsync(PendingDecision decision)
        {
            // A payload without limit (a long escalation, a whole proposed plan) is refused, never cut mid-JSON (TASK-167)
            var escalationJson = decision.Escalation is null ? null : JsonSerializer.Serialize(decision.Escalation, JsonOptions);
            var size = System.Text.Encoding.UTF8.GetByteCount(decision.Question ?? "")
                       + System.Text.Encoding.UTF8.GetByteCount(escalationJson ?? "")
                       + System.Text.Encoding.UTF8.GetByteCount(decision.ProposalJson ?? "");
            if (size > MaxPayloadBytes)
                throw new DecisionTooLargeException(decision.Id, size);

            var now = DateTime.UtcNow;
            decision.CreatedAt = AsUtc(decision.CreatedAt);
            await _repository.CreateAsync(new PendingDecisionEntity
            {
                DecisionId = decision.Id,
                ProjectId = decision.ProjectId,
                TaskId = decision.TaskId,
                Disposition = (int)decision.Disposition,
                Source = (int)decision.Source,
                QuestionJson = decision.Question,
                EscalationJson = escalationJson,
                DecisionCreatedAt = decision.CreatedAt,
                TimeoutSeconds = decision.Timeout is { } t ? (long)t.TotalSeconds : null,
                TimeoutAt = decision.TimeoutAt,
                Resolution = decision.Resolution,
                ResolutionKind = decision.ResolutionKind is { } k ? (int)k : null,
                ResolvedAt = decision.ResolvedAt,
                PathJson = decision.Path.Count == 0 ? null : JsonSerializer.Serialize(decision.Path.Select(l => (int)l)),
                ProposalJson = decision.ProposalJson,
                AnsweredBy = decision.AnsweredBy is { } by ? (int)by : null,
                AnswerReason = decision.AnswerReason,
                AgentAnswer = decision.AgentAnswer,
                ReviewedAt = decision.ReviewedAt,
                RevisedAt = decision.RevisedAt,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        public async Task<PendingDecision?> GetUnresolvedForTaskAsync(string taskId)
        {
            var entities = await _repository.ReadAsync(
                filter: e => e.TaskId == taskId && e.ResolutionKind == null, orderBy: null, limit: null, offset: null);
            return entities.Select(ToModel).OrderByDescending(d => d.CreatedAt).FirstOrDefault();
        }

        public async Task<PendingDecision?> GetByIdAsync(string decisionId)
        {
            var entity = await _repository.ReadAsync(e => e.DecisionId == decisionId, CancellationToken.None);
            return entity is null ? null : ToModel(entity);
        }

        /// <summary>The task's answered and timed-out decisions, newest first: where an answer is read back (TASK-022).</summary>
        public async Task<List<PendingDecision>> GetResolvedForTaskAsync(string taskId)
        {
            var entities = await _repository.ReadAsync(
                filter: e => e.TaskId == taskId && e.ResolutionKind != null, orderBy: null, limit: null, offset: null);
            return entities.Select(ToModel).OrderByDescending(d => d.ResolvedAt).ToList();
        }

        /// <summary>Every decision of <paramref name="source"/> the task ever had, answered and open alike.</summary>
        public async Task<int> CountForTaskAsync(string taskId, PendingDecisionSource source)
        {
            var sourceInt = (int)source;
            return (int)await _repository.CountAsync(e => e.TaskId == taskId && e.Source == sourceInt);
        }

        /// <summary>Every decision of the project, open and resolved, oldest first: what its overseer reads (TASK-204).</summary>
        public async Task<List<PendingDecision>> GetForProjectAsync(string projectId)
        {
            var entities = await _repository.ReadAsync(
                filter: e => e.ProjectId == projectId, orderBy: null, limit: null, offset: null);
            return entities.Select(ToModel).OrderBy(d => d.CreatedAt).ToList();
        }

        /// <summary>The project's decisions answered with words (not timed out), oldest first: what Dragon answers from (TASK-206).</summary>
        public async Task<List<PendingDecision>> GetAnsweredForProjectAsync(string projectId)
        {
            var answered = (int)PendingDecisionResolution.Answered;
            var entities = await _repository.ReadAsync(
                filter: e => e.ProjectId == projectId && e.ResolutionKind == answered && e.Resolution != null,
                orderBy: null, limit: null, offset: null);
            return entities.Select(ToModel).OrderBy(d => d.CreatedAt).ToList();
        }

        public async Task<List<PendingDecision>> GetUnresolvedForProjectAsync(string projectId)
        {
            var entities = await _repository.ReadAsync(
                filter: e => e.ProjectId == projectId && e.ResolutionKind == null, orderBy: null, limit: null, offset: null);
            return entities.Select(ToModel).ToList();
        }

        /// <summary>
        /// The project's own decisions, those asked for the whole project rather than one task (an empty task id; the
        /// analyzer's questions, TASK-170), created at or after <paramref name="since"/>, oldest first.
        /// </summary>
        public async Task<List<PendingDecision>> GetProjectLevelAsync(string projectId, DateTime since)
        {
            var entities = await _repository.ReadAsync(
                filter: e => e.ProjectId == projectId && e.TaskId == "" && e.CreatedAt >= since,
                orderBy: null, limit: null, offset: null);
            return entities.Select(ToModel).OrderBy(d => d.CreatedAt).ToList();
        }

        /// <summary>
        /// The project's answers an agent gave that the person has not yet kept or overturned (TASK-208), oldest first.
        /// </summary>
        public async Task<List<PendingDecision>> GetAwaitingReviewForProjectAsync(string projectId)
        {
            var answered = (int)PendingDecisionResolution.Answered;
            var person = (int)QuestionLevel.Person;
            var entities = await _repository.ReadAsync(
                filter: e => e.ProjectId == projectId && e.ResolutionKind == answered && e.AnsweredBy != null
                    && e.AnsweredBy != person && e.ReviewedAt == null,
                orderBy: null, limit: null, offset: null);
            return entities.Select(ToModel).OrderBy(d => d.CreatedAt).ToList();
        }

        /// <summary>
        /// The person keeps (<paramref name="overturnedWith"/> null) or overturns an agent's answer, once (TASK-208). An
        /// overturn stores their answer as the resolution, keeps the agent's in <c>AgentAnswer</c>, and dates the
        /// resolution now, so the task hears it last. False when the decision is unknown or not awaiting review.
        /// </summary>
        public async Task<bool> ReviewAsync(string decisionId, string? overturnedWith, DateTime at)
        {
            await _resolveLock.WaitAsync();
            try
            {
                var entity = await _repository.ReadAsync(e => e.DecisionId == decisionId, CancellationToken.None);
                if (entity is null || !ToModel(entity).AwaitsReview)
                    return false;

                entity.ReviewedAt = AsUtc(at);
                entity.AgentAnswer ??= entity.Resolution;
                if (overturnedWith != null)
                {
                    entity.Resolution = overturnedWith;
                    entity.ResolvedAt = AsUtc(at);
                }
                entity.UpdatedAt = DateTime.UtcNow;
                await _repository.UpdateAsync(entity);
                return true;
            }
            finally
            {
                _resolveLock.Release();
            }
        }

        /// <summary>The task's overturned answers whose plan revision has not run yet, oldest first (TASK-208).</summary>
        public async Task<List<PendingDecision>> GetOverturnedUnrevisedForTaskAsync(string taskId)
        {
            var entities = await _repository.ReadAsync(
                filter: e => e.TaskId == taskId && e.ReviewedAt != null && e.AgentAnswer != null && e.RevisedAt == null,
                orderBy: null, limit: null, offset: null);
            return entities.Select(ToModel).Where(d => d.IsOverturned).OrderBy(d => d.ResolvedAt).ToList();
        }

        /// <summary>Records that the plan revision after an overturn ran. False when the decision is unknown.</summary>
        public async Task<bool> MarkRevisedAsync(string decisionId, DateTime at)
        {
            await _resolveLock.WaitAsync();
            try
            {
                var entity = await _repository.ReadAsync(e => e.DecisionId == decisionId, CancellationToken.None);
                if (entity is null)
                    return false;
                entity.RevisedAt = AsUtc(at);
                entity.UpdatedAt = DateTime.UtcNow;
                await _repository.UpdateAsync(entity);
                return true;
            }
            finally
            {
                _resolveLock.Release();
            }
        }

        public async Task<List<PendingDecision>> GetExpiredAsync(DateTime now)
        {
            var entities = await _repository.ReadAsync(
                filter: e => e.ResolutionKind == null && e.TimeoutAt != null && e.TimeoutAt <= now,
                orderBy: null, limit: null, offset: null);
            return entities.Select(ToModel).ToList();
        }

        /// <summary>Resolves a decision once. False when it is unknown or already resolved.</summary>
        public async Task<bool> ResolveAsync(string decisionId, PendingDecisionResolution kind, string? resolution, DateTime at)
        {
            await _resolveLock.WaitAsync();
            try
            {
                var entity = await _repository.ReadAsync(e => e.DecisionId == decisionId, CancellationToken.None);
                if (entity is null || entity.ResolutionKind is not null)
                    return false;

                entity.ResolutionKind = (int)kind;
                entity.Resolution = resolution;
                entity.ResolvedAt = AsUtc(at);
                entity.UpdatedAt = DateTime.UtcNow;
                await _repository.UpdateAsync(entity);
                return true;
            }
            finally
            {
                _resolveLock.Release();
            }
        }

        /// <summary>
        /// Stores the escalation as its automatic route left it, so the resumed agent hears what was done (TASK-022).
        /// False when the decision is unknown.
        /// </summary>
        public async Task<bool> RecordEscalationOutcomeAsync(string decisionId, EscalationAlert escalation)
        {
            await _resolveLock.WaitAsync();
            try
            {
                var entity = await _repository.ReadAsync(e => e.DecisionId == decisionId, CancellationToken.None);
                if (entity is null)
                    return false;

                entity.EscalationJson = JsonSerializer.Serialize(escalation, JsonOptions);
                entity.UpdatedAt = DateTime.UtcNow;
                await _repository.UpdateAsync(entity);
                return true;
            }
            finally
            {
                _resolveLock.Release();
            }
        }

        /// <summary>A Local time converts; an Unspecified one is taken as UTC, which is how every caller here passes it.</summary>
        private static DateTime AsUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Local => value.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value
        };

        private List<QuestionLevel> ReadPath(PendingDecisionEntity e)
        {
            if (string.IsNullOrEmpty(e.PathJson))
                return new List<QuestionLevel>();
            try
            {
                return (JsonSerializer.Deserialize<int[]>(e.PathJson) ?? Array.Empty<int>()).Select(l => (QuestionLevel)l).ToList();
            }
            catch (JsonException ex)
            {
                _logger?.LogWarning(ex, "Unreadable chain path on pending decision {Id}", e.DecisionId);
                return new List<QuestionLevel>();
            }
        }

        private PendingDecision ToModel(PendingDecisionEntity e)
        {
            EscalationAlert? escalation = null;
            if (!string.IsNullOrEmpty(e.EscalationJson))
            {
                try { escalation = JsonSerializer.Deserialize<EscalationAlert>(e.EscalationJson, JsonOptions); }
                catch (JsonException ex) { _logger?.LogWarning(ex, "Unreadable escalation on pending decision {Id}", e.DecisionId); }
            }

            return new PendingDecision
            {
                Id = e.DecisionId,
                ProjectId = e.ProjectId,
                TaskId = e.TaskId,
                Disposition = (EscalationDisposition)e.Disposition,
                Source = (PendingDecisionSource)e.Source,
                Question = e.QuestionJson,
                Escalation = escalation,
                CreatedAt = DateTime.SpecifyKind(e.DecisionCreatedAt, DateTimeKind.Utc),
                Timeout = e.TimeoutSeconds is { } s ? TimeSpan.FromSeconds(s) : null,
                Resolution = e.Resolution,
                ResolutionKind = e.ResolutionKind is { } k ? (PendingDecisionResolution)k : null,
                ResolvedAt = e.ResolvedAt is { } r ? DateTime.SpecifyKind(r, DateTimeKind.Utc) : null,
                Path = ReadPath(e),
                ProposalJson = e.ProposalJson,
                AnsweredBy = e.AnsweredBy is { } by ? (QuestionLevel)by : null,
                AnswerReason = e.AnswerReason,
                AgentAnswer = e.AgentAnswer,
                ReviewedAt = e.ReviewedAt is { } rv ? DateTime.SpecifyKind(rv, DateTimeKind.Utc) : null,
                RevisedAt = e.RevisedAt is { } rs ? DateTime.SpecifyKind(rs, DateTimeKind.Utc) : null
            };
        }
    }

    /// <summary>A decision whose payloads are over <see cref="SqlPendingDecisionRepository.MaxPayloadBytes"/> (TASK-167).</summary>
    public sealed class DecisionTooLargeException(string decisionId, int bytes)
        : InvalidOperationException($"Decision {decisionId} holds {bytes / 1024} KB of question, escalation and proposal; " +
                                    $"the most a decision may hold is {SqlPendingDecisionRepository.MaxPayloadBytes / 1024} KB.")
    {
        public int Bytes { get; } = bytes;
    }
}
