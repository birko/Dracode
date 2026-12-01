using Birko.Data.SQL.Repositories;
using DraCode.KoboldLair.Data.Entities;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Data.Repositories.Sql
{
    /// <summary>
    /// The run records of <see cref="RunRegistry"/> (TASK-185) in <c>runs</c> on the shared database, one row per run.
    /// </summary>
    public class SqlRunRepository : IRunStore
    {
        private readonly StoreRepository<RunEntity> _repository;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly ILogger? _logger;

        /// <summary>On the SQLite file at <paramref name="dbPath"/> (tests, and the default database).</summary>
        public SqlRunRepository(string dbPath, ILogger? logger = null)
            : this(DataStores.SqLite(dbPath), logger)
        {
        }

        /// <summary>On the configured backend (TASK-200).</summary>
        public SqlRunRepository(Birko.Data.Stores.IStoreFactory factory, ILogger? logger = null)
        {
            _repository = new StoreRepository<RunEntity>(factory);
            _logger = logger;
        }

        public async Task InitializeAsync()
        {
            await _repository.CreateSchemaAsync();
            _logger?.LogInformation("Run repository initialized");
        }

        public async Task<IReadOnlyList<RunRegistry.RunRecord>> LoadAllAsync()
        {
            var rows = await _repository.ReadAsync(filter: null, orderBy: null, limit: null, offset: null);
            return rows.Select(ToRecord).ToList();
        }

        public async Task UpsertAsync(RunRegistry.RunRecord run)
        {
            var id = run.RunId.ToString();
            await _lock.WaitAsync();
            try
            {
                var row = await _repository.ReadAsync(e => e.RunId == id, CancellationToken.None);
                if (row == null)
                {
                    row = new RunEntity { RunId = id };
                    Fill(row, run);
                    await _repository.CreateAsync(row);
                }
                else
                {
                    Fill(row, run);
                    row.UpdatedAt = DateTime.UtcNow;
                    await _repository.UpdateAsync(row);
                }
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task DeleteAsync(Guid runId)
        {
            var id = runId.ToString();
            await _lock.WaitAsync();
            try
            {
                var row = await _repository.ReadAsync(e => e.RunId == id, CancellationToken.None);
                if (row != null)
                    await _repository.DeleteAsync(row);
            }
            finally
            {
                _lock.Release();
            }
        }

        private static void Fill(RunEntity row, RunRegistry.RunRecord run)
        {
            row.Owner = run.Owner;
            row.Mode = run.Mode;
            row.ProjectId = run.ProjectId;
            row.TaskId = run.TaskId;
            row.Prompt = run.Prompt;
            row.State = (int)run.State;
            row.StartedAt = run.StartedAt;
            row.CompletedAt = run.CompletedAt;
            row.CompletedSteps = run.CompletedSteps;
            row.TotalSteps = run.TotalSteps;
            row.Summary = run.Summary;
        }

        private static RunRegistry.RunRecord ToRecord(RunEntity row) => new()
        {
            RunId = Guid.Parse(row.RunId),
            Owner = row.Owner,
            Mode = row.Mode,
            ProjectId = row.ProjectId,
            TaskId = row.TaskId,
            Prompt = row.Prompt,
            State = (RunRegistry.RunState)row.State,
            StartedAt = row.StartedAt,
            CompletedAt = row.CompletedAt,
            CompletedSteps = row.CompletedSteps,
            TotalSteps = row.TotalSteps,
            Summary = row.Summary
        };
    }
}
