using System.Text.Json;
using Birko.Data.SQL.Repositories;
using Birko.Data.Stores;
using DraCode.KoboldLair.Data.Entities;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Data.Repositories.Sql
{
    /// <summary>
    /// SQL-backed repository for Dragon conversation history.
    /// Replaces fire-and-forget file I/O with serialized database writes.
    /// Uses a per-project semaphore to prevent concurrent write races.
    /// </summary>
    public class SqlHistoryRepository
    {
        private readonly StoreRepository<DragonHistoryEntity> _repository;
        private readonly ILogger<SqlHistoryRepository>? _logger;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };

        /// <summary>On the SQLite file at <paramref name="dbPath"/> (tests, and the default database).</summary>
        public SqlHistoryRepository(string dbPath, ILogger<SqlHistoryRepository>? logger = null)
            : this(DataStores.SqLite(dbPath), logger)
        {
        }

        /// <summary>On the configured backend (TASK-200).</summary>
        public SqlHistoryRepository(Birko.Data.Stores.IStoreFactory factory, ILogger<SqlHistoryRepository>? logger = null)
        {
            _repository = new StoreRepository<DragonHistoryEntity>(factory);
            _logger = logger;
        }

        public async Task InitializeAsync()
        {
            await _repository.CreateSchemaAsync();
            _logger?.LogInformation("SQLite history repository initialized");
        }

        /// <summary>
        /// Saves message history for a project. Serialized via semaphore to prevent races.
        /// </summary>
        public Task SaveHistoryAsync<T>(string projectFolder, List<T> messages) =>
            SaveAsync(NormalizeFolder(projectFolder), messages);

        /// <summary>
        /// Saves a user's home conversation (TASK-149): Dragon with no project selected. Stored in the same table under
        /// <see cref="HomeKey"/>, which is not a path, so it never meets a project folder's key.
        /// </summary>
        public Task SaveHomeHistoryAsync<T>(string ownerSub, List<T> messages) => SaveAsync(HomeKey(ownerSub), messages);

        /// <summary>Loads a user's home conversation, or null when none is saved.</summary>
        public async Task<string?> LoadHomeHistoryJsonAsync(string ownerSub)
        {
            var key = HomeKey(ownerSub);
            var entity = await _repository.ReadAsync(e => e.ProjectFolder == key, CancellationToken.None);
            return entity?.MessagesJson;
        }

        /// <summary>The key of a user's home conversation.</summary>
        public static string HomeKey(string ownerSub) => $"home:{ownerSub}";

        private async Task SaveAsync<T>(string normalizedFolder, List<T> messages)
        {
            await _writeLock.WaitAsync();
            try
            {
                var json = JsonSerializer.Serialize(messages, JsonOptions);

                var existing = await _repository.ReadAsync(
                    e => e.ProjectFolder == normalizedFolder, CancellationToken.None);

                if (existing != null)
                {
                    existing.MessagesJson = json;
                    existing.MessageCount = messages.Count;
                    existing.UpdatedAt = DateTime.UtcNow;
                    await _repository.UpdateAsync(existing);
                }
                else
                {
                    var entity = new DragonHistoryEntity
                    {
                        ProjectFolder = normalizedFolder,
                        MessagesJson = json,
                        MessageCount = messages.Count,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    };
                    await _repository.CreateAsync(entity);
                }
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <summary>
        /// Loads message history for a project.
        /// </summary>
        public async Task<string?> LoadHistoryJsonAsync(string projectFolder)
        {
            var normalizedFolder = NormalizeFolder(projectFolder);
            var entity = await _repository.ReadAsync(
                e => e.ProjectFolder == normalizedFolder, CancellationToken.None);

            return entity?.MessagesJson;
        }

        /// <summary>
        /// Removes a project's conversation (TASK-368): it is kept by folder, so the next project of that name would open with it.
        /// Returns whether there was one.
        /// </summary>
        public async Task<bool> DeleteHistoryAsync(string projectFolder)
        {
            var folder = NormalizeFolder(projectFolder);
            await _writeLock.WaitAsync();
            try
            {
                var entity = await _repository.ReadAsync(e => e.ProjectFolder == folder, CancellationToken.None);
                if (entity == null)
                    return false;
                await _repository.DeleteAsync(entity);
                return true;
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private static string NormalizeFolder(string folder) =>
            Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace('\\', '/');
    }
}
