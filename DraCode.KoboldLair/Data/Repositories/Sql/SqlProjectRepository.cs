using Birko.Data.SQL.Repositories;
using Birko.Data.Stores;
using DraCode.KoboldLair.Data.Entities;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Data.Repositories.Sql
{
    /// <summary>
    /// SQL-backed project repository using Birko.Data with SQLite.
    /// Replaces JSON file storage with transactional database writes.
    /// </summary>
    public class SqlProjectRepository : IProjectRepository
    {
        private readonly StoreRepository<ProjectEntity> _repository;
        private readonly ILogger<SqlProjectRepository>? _logger;

        // In-memory cache for fast reads (synced with DB on writes)
        private readonly object _lock = new();
        private List<Project> _cache = new();
        private bool _cacheLoaded = false;

        /// <summary>On the SQLite file at <paramref name="dbPath"/> (tests, and the default database).</summary>
        public SqlProjectRepository(string dbPath, ILogger<SqlProjectRepository>? logger = null)
            : this(DataStores.SqLite(dbPath), logger)
        {
        }

        /// <summary>On the configured backend (TASK-200).</summary>
        public SqlProjectRepository(Birko.Data.Stores.IStoreFactory factory, ILogger<SqlProjectRepository>? logger = null)
        {
            _repository = new StoreRepository<ProjectEntity>(factory);
            _logger = logger;
            _logger?.LogInformation("Project repository on {Backend}", factory.Backend);
        }

        /// <summary>
        /// Ensures the database schema is created and cache is loaded.
        /// Must be called once at startup.
        /// </summary>
        public async Task InitializeAsync()
        {
            await _repository.CreateSchemaAsync();
            EnsureColumns();
            await LoadCacheAsync();
            _logger?.LogInformation("Loaded {Count} project(s) from database", _cache.Count);
        }

        /// <summary>
        /// Adds columns an older <c>projects</c> table lacks, such as <see cref="ProjectEntity.LifecycleEnabled"/> (TASK-211):
        /// <c>CreateSchemaAsync</c> never alters an existing table. Off SQL there are no fixed columns.
        /// </summary>
        private void EnsureColumns()
        {
            try
            {
                if (_repository.Connector is not { } connector)
                    return;
                foreach (var drift in connector.EnsureColumns(typeof(ProjectEntity)))
                    _logger?.LogInformation("Added missing column {Table}.{Column} ({Type})", drift.Table, drift.Column, drift.Declared);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Could not add missing projects columns — project writes may fail");
            }
        }

        private async Task LoadCacheAsync()
        {
            var entities = await _repository.ReadAsync(filter: null, orderBy: null, limit: null, offset: null);
            lock (_lock)
            {
                _cache = entities.Select(EntityMapper.ToProject).ToList();
                _cacheLoaded = true;
            }
        }

        private void EnsureCache()
        {
            if (!_cacheLoaded)
                LoadCacheAsync().GetAwaiter().GetResult();
        }

        #region CRUD Operations

        public void Add(Project project)
        {
            AddAsync(project).GetAwaiter().GetResult();
        }

        public async Task AddAsync(Project project)
        {
            project.Timestamps.CreatedAt ??= DateTime.UtcNow; // one moved from projects.json has its own (TASK-406)
            project.Timestamps.UpdatedAt = DateTime.UtcNow;

            var entity = EntityMapper.ToEntity(project);
            await _repository.CreateAsync(entity);

            lock (_lock)
            {
                _cache.Add(project);
            }

            _logger?.LogInformation("Added project: {ProjectId} - {ProjectName}", project.Id, project.Name);
        }

        public void Update(Project project)
        {
            UpdateAsync(project).GetAwaiter().GetResult();
        }

        public async Task UpdateAsync(Project project)
        {
            EnsureCache();
            project.Timestamps.UpdatedAt = DateTime.UtcNow;

            // Find existing entity by ProjectId
            var existing = await _repository.ReadAsync(e => e.ProjectId == project.Id, CancellationToken.None);
            if (existing == null)
                throw new InvalidOperationException($"Project not found: {project.Id}");

            EntityMapper.UpdateEntity(existing, project);
            await _repository.UpdateAsync(existing);

            lock (_lock)
            {
                var index = _cache.FindIndex(p => p.Id == project.Id);
                if (index >= 0)
                    _cache[index] = project;
            }

            _logger?.LogInformation("Updated project: {ProjectId} - {ProjectName}", project.Id, project.Name);
        }

        public void Delete(string id)
        {
            DeleteAsync(id).GetAwaiter().GetResult();
        }

        public async Task DeleteAsync(string id)
        {
            EnsureCache();
            var existing = await _repository.ReadAsync(e => e.ProjectId == id, CancellationToken.None);
            if (existing != null)
            {
                await _repository.DeleteAsync(existing);
                lock (_lock)
                {
                    _cache.RemoveAll(p => p.Id == id);
                }
                _logger?.LogInformation("Deleted project: {ProjectId}", id);
            }
        }

        #endregion

        #region Query Operations

        public Project? GetById(string id)
        {
            EnsureCache();
            lock (_lock)
            {
                return _cache.FirstOrDefault(p => p.Id == id);
            }
        }

        public Project? GetByName(string name)
        {
            EnsureCache();
            lock (_lock)
            {
                var project = _cache.FirstOrDefault(p =>
                    p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

                if (project != null)
                    return project;

                var sanitizedSearchName = SanitizeProjectName(name);
                return _cache.FirstOrDefault(p =>
                    SanitizeProjectName(p.Name).Equals(sanitizedSearchName, StringComparison.OrdinalIgnoreCase));
            }
        }

        public Project? GetBySpecificationPath(string specPath)
        {
            EnsureCache();
            lock (_lock)
            {
                var normalizedPath = NormalizeSpecPath(specPath);
                return _cache.FirstOrDefault(p =>
                    string.Equals(NormalizeSpecPath(p.Paths.Specification), normalizedPath, StringComparison.OrdinalIgnoreCase));
            }
        }

        public List<Project> GetAll()
        {
            EnsureCache();
            lock (_lock)
            {
                return new List<Project>(_cache);
            }
        }

        public List<Project> GetAllForOwner(string ownerId)
        {
            EnsureCache();
            lock (_lock)
            {
                return _cache.Where(p => p.OwnerId == ownerId).ToList();
            }
        }

        public List<Project> GetByStatus(ProjectStatus status)
        {
            EnsureCache();
            lock (_lock)
            {
                return _cache.Where(p => p.Status == status).ToList();
            }
        }

        public List<Project> GetByStatuses(params ProjectStatus[] statuses)
        {
            EnsureCache();
            lock (_lock)
            {
                return _cache.Where(p => statuses.Contains(p.Status)).ToList();
            }
        }

        public int Count()
        {
            EnsureCache();
            lock (_lock)
            {
                return _cache.Count;
            }
        }

        #endregion

        #region Agent Configuration

        public AgentConfig? GetAgentConfig(string projectId, string agentType)
        {
            var project = GetById(projectId);
            if (project == null) return null;

            return agentType.ToLowerInvariant() switch
            {
                "wyrm" => project.Agents.Wyrm,
                "wyvern" => project.Agents.Wyvern,
                "drake" => project.Agents.Drake,
                "kobold-planner" or "koboldplanner" or "planner" => project.Agents.KoboldPlanner,
                "kobold" => project.Agents.Kobold,
                _ => null
            };
        }

        public int GetMaxParallel(string projectId, string agentType, int defaultValue = 1)
        {
            var agentConfig = GetAgentConfig(projectId, agentType);
            return agentConfig?.MaxParallel ?? defaultValue;
        }

        public async Task SetAgentLimitAsync(string projectId, string agentType, int maxParallel)
        {
            if (maxParallel < 1)
                throw new ArgumentException("Max parallel must be at least 1", nameof(maxParallel));

            var project = GetById(projectId)
                ?? throw new InvalidOperationException($"Project not found: {projectId}");

            GetAgentConfigInternal(project, agentType).MaxParallel = maxParallel;
            await UpdateAsync(project);
        }

        public async Task SetAgentTimeoutAsync(string projectId, string agentType, int timeoutSeconds)
        {
            if (timeoutSeconds < 0)
                throw new ArgumentException("Timeout must be non-negative", nameof(timeoutSeconds));

            var project = GetById(projectId)
                ?? throw new InvalidOperationException($"Project not found: {projectId}");

            GetAgentConfigInternal(project, agentType).Timeout = timeoutSeconds;
            await UpdateAsync(project);
        }

        public int GetAgentTimeout(string projectId, string agentType)
        {
            var agentConfig = GetAgentConfig(projectId, agentType);
            return agentConfig?.Timeout ?? 0;
        }

        public async Task SetAgentEnabledAsync(string projectId, string agentType, bool enabled)
        {
            var project = GetById(projectId)
                ?? throw new InvalidOperationException($"Project not found: {projectId}");

            GetAgentConfigInternal(project, agentType).Enabled = enabled;
            await UpdateAsync(project);
        }

        public bool IsAgentEnabled(string projectId, string agentType)
        {
            var agentConfig = GetAgentConfig(projectId, agentType);
            return agentConfig?.Enabled ?? false;
        }

        public async Task SetProjectProviderAsync(string projectId, string agentType, string? provider, string? model = null)
        {
            var project = GetById(projectId)
                ?? throw new InvalidOperationException($"Project not found: {projectId}");

            var agentConfig = GetAgentConfigInternal(project, agentType);
            agentConfig.Provider = provider;
            agentConfig.Model = model;
            await UpdateAsync(project);
        }

        public string? GetProjectProvider(string projectId, string agentType)
        {
            return GetAgentConfig(projectId, agentType)?.Provider;
        }

        public string? GetProjectModel(string projectId, string agentType)
        {
            return GetAgentConfig(projectId, agentType)?.Model;
        }

        #endregion

        #region Security / External Paths

        /// <summary>
        /// What may be granted as an external path (TASK-122): a fully qualified path, resolved (so <c>C:\a\..\b</c> is
        /// stored as <c>C:\b</c>, and a name like <c>release..notes</c> is fine), and not a filesystem root, which would
        /// open the whole disk. Checked before resolving: a relative path would otherwise resolve against the server's
        /// working directory. Agents' access is then checked by Birko's <c>PathHelper.IsPathSafe</c> against what is stored.
        /// </summary>
        /// <exception cref="ArgumentException">The path is empty, not absolute, or a root.</exception>
        public static string ResolveExternalPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("An external path is required.", nameof(path));
            if (!Path.IsPathFullyQualified(path))
                throw new ArgumentException($"'{path}' is not an absolute path; give the full path to the folder.", nameof(path));

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"'{path}' is the root of a drive or file system; give a folder inside it.", nameof(path));
            return full;
        }

        public async Task AddAllowedExternalPathAsync(string projectId, string path)
        {
            var canonicalPath = ResolveExternalPath(path);
            var project = GetById(projectId)
                ?? throw new InvalidOperationException($"Project not found: {projectId}");

            if (!project.Security.AllowedExternalPaths.Contains(canonicalPath, StringComparer.OrdinalIgnoreCase))
            {
                project.Security.AllowedExternalPaths.Add(canonicalPath);
            }
            // A grant in workspace mode, which grants none, moves the project to relaxed (TASK-246)
            Models.Configuration.SandboxModes.RelaxForGrantedPaths(project.Security);
            await UpdateAsync(project);
        }

        public async Task<bool> RemoveAllowedExternalPathAsync(string projectId, string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            // A separator at the end, in what is asked or in what an older version stored, is the same folder (TASK-364)
            static string Folder(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
            var canonicalPath = Folder(path);
            var project = GetById(projectId);
            if (project == null) return false;

            var removed = project.Security.AllowedExternalPaths.RemoveAll(
                p => !string.IsNullOrWhiteSpace(p) && Folder(p).Equals(canonicalPath, StringComparison.OrdinalIgnoreCase));

            if (removed > 0)
            {
                await UpdateAsync(project);
                return true;
            }
            return false;
        }

        public IReadOnlyList<string> GetAllowedExternalPaths(string projectId)
        {
            var project = GetById(projectId);
            return project?.Security.AllowedExternalPaths.ToList().AsReadOnly()
                ?? (IReadOnlyList<string>)Array.Empty<string>();
        }

        public async Task SetSandboxModeAsync(string projectId, string mode)
        {
            var validModes = new[] { "workspace", "relaxed", "strict" };
            if (!validModes.Contains(mode.ToLowerInvariant()))
                throw new ArgumentException($"Invalid sandbox mode: {mode}. Valid modes: {string.Join(", ", validModes)}");

            var project = GetById(projectId)
                ?? throw new InvalidOperationException($"Project not found: {projectId}");

            project.Security.SandboxMode = mode.ToLowerInvariant();
            await UpdateAsync(project);
        }

        public string GetSandboxMode(string projectId)
        {
            var project = GetById(projectId);
            return project?.Security.SandboxMode ?? "workspace";
        }

        #endregion

        #region Helpers

        private static AgentConfig GetAgentConfigInternal(Project project, string agentType)
        {
            return agentType.ToLowerInvariant() switch
            {
                "wyrm" => project.Agents.Wyrm,
                "wyvern" => project.Agents.Wyvern,
                "drake" => project.Agents.Drake,
                "kobold-planner" or "koboldplanner" or "planner" => project.Agents.KoboldPlanner,
                "kobold" => project.Agents.Kobold,
                _ => throw new ArgumentException($"Unknown agent type: {agentType}")
            };
        }

        /// <summary>
        /// Full path with the platform separator, so a path stored with mixed separators (a forward-slash ProjectsPath
        /// combined with Path.Combine) matches its normalised form. Empty stays empty.
        /// </summary>
        // A backslash is a separator on every system here, as on Windows: a path written on Windows (or with mixed
        // separators) is found on Linux too (TASK-008)
        private static string NormalizeSpecPath(string? path) =>
            string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path.Replace('\\', '/'));

        private static string SanitizeProjectName(string projectName)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            var sanitized = string.Join("_", projectName.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));
            return sanitized.Trim().Replace(" ", "-").ToLowerInvariant();
        }

        #endregion
    }
}
