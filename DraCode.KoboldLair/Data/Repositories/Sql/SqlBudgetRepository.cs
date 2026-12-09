using Birko.Data.SQL.Repositories;
using DraCode.KoboldLair.Data.Entities;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Data.Repositories.Sql
{
    /// <summary>
    /// The budgets an admin set (TASK-163), one row in <c>budget_settings</c> on the shared database. None until the
    /// first change, so appsettings holds until then.
    /// </summary>
    public class SqlBudgetRepository
    {
        private readonly StoreRepository<BudgetSettingsEntity> _repository;
        private readonly ILogger? _logger;

        /// <summary>On the SQLite file at <paramref name="dbPath"/> (tests, and the default database).</summary>
        public SqlBudgetRepository(string dbPath, ILogger? logger = null)
            : this(DataStores.SqLite(dbPath), logger)
        {
        }

        /// <summary>On the configured backend (TASK-200).</summary>
        public SqlBudgetRepository(Birko.Data.Stores.IStoreFactory factory, ILogger? logger = null)
        {
            _repository = new StoreRepository<BudgetSettingsEntity>(factory);
            _logger = logger;
        }

        public async Task InitializeAsync()
        {
            await _repository.CreateSchemaAsync();
            // CreateSchemaAsync never alters an existing table: add the columns it lacks (TaskBudgetUsd, TASK-027)
            try
            {
                if (_repository.Connector is { } connector)
                    foreach (var drift in connector.EnsureColumns(typeof(BudgetSettingsEntity)))
                        _logger?.LogInformation("Added missing column {Table}.{Column} ({Type})", drift.Table, drift.Column, drift.Declared);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Could not add missing budget_settings columns");
            }
            _logger?.LogInformation("SQLite budget repository initialized");
        }

        /// <summary>The stored budgets, or null when nobody has changed them.</summary>
        public async Task<BudgetSettingsEntity?> GetAsync() =>
            (await _repository.ReadAsync(CancellationToken.None)).OrderByDescending(e => e.UpdatedAt).FirstOrDefault();

        public async Task SaveAsync(double daily, double monthly, double project, double threshold, string? updatedBy,
            double task = 0)
        {
            var existing = await GetAsync();
            var row = existing ?? new BudgetSettingsEntity { CreatedAt = DateTime.UtcNow };
            row.DailyBudgetUsd = daily;
            row.MonthlyBudgetUsd = monthly;
            row.ProjectBudgetUsd = project;
            row.WarningThresholdPercent = threshold;
            row.TaskBudgetUsd = task;
            row.UpdatedBy = updatedBy;
            row.UpdatedAt = DateTime.UtcNow;
            if (existing != null) await _repository.UpdateAsync(row);
            else await _repository.CreateAsync(row);
        }
    }
}
