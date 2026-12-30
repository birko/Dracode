using Birko.AI;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;
using Birko.AI.Resilience.Services;
using System.Collections.Concurrent;
using KoboldModel = DraCode.KoboldLair.Models.Agents.Kobold;

namespace DraCode.KoboldLair.Factories
{
    /// <summary>
    /// Factory for creating and managing Kobold worker agents.
    /// Maintains a registry of all Kobold instances for tracking and management.
    /// </summary>
    public class KoboldFactory
    {
        private readonly ConcurrentDictionary<Guid, KoboldModel> _kobolds;
        private readonly AgentOptions? _defaultOptions;
        private readonly Dictionary<string, string>? _defaultConfig;
        private readonly IProjectRepository? _projectRepository;
        private readonly ILoggerFactory _loggerFactory;
        private readonly KoboldLairConfiguration _koboldLairConfig;
        private readonly ProviderRateLimiter? _rateLimiter;
        private readonly CostTrackingService? _costTracker;
        private readonly RunEvents? _runEventSource;

        // Places taken for Kobolds not assigned yet, per project (TASK-378); the lock covers the count and the taking
        private readonly object _placeGate = new();
        private readonly Dictionary<string, int> _reservedPlaces = new();

        /// <summary>
        /// Gets the total number of Kobolds managed by this factory
        /// </summary>
        public int TotalKobolds => _kobolds.Count;

        /// <summary>
        /// Creates a new KoboldFactory with optional default settings
        /// </summary>
        public KoboldFactory(
            IProjectRepository? projectRepository,
            ILoggerFactory loggerFactory,
            KoboldLairConfiguration koboldLairConfig,
            AgentOptions? defaultOptions = null,
            Dictionary<string, string>? defaultConfig = null,
            ProviderRateLimiter? rateLimiter = null,
            CostTrackingService? costTracker = null,
            RunEvents? runEventSource = null)
        {
            _kobolds = new ConcurrentDictionary<Guid, KoboldModel>();
            _projectRepository = projectRepository;
            _loggerFactory = loggerFactory;
            _koboldLairConfig = koboldLairConfig;
            _defaultOptions = defaultOptions;
            _defaultConfig = defaultConfig;
            _rateLimiter = rateLimiter;
            _costTracker = costTracker;
            _runEventSource = runEventSource;
        }

        /// <summary>
        /// Creates a new Kobold with the specified provider and agent type
        /// </summary>
        /// <param name="provider">LLM provider: "openai", "azureopenai", "claude", "gemini", "ollama", "githubcopilot"</param>
        /// <param name="agentType">Type of agent: "csharp", "cpp", "javascript", "react", "php", "python", "svg", "bitmap", etc.</param>
        /// <param name="options">Optional agent options (overrides default)</param>
        /// <param name="config">Optional provider configuration (overrides default)</param>
        /// <returns>Newly created Kobold instance</returns>
        public KoboldModel CreateKobold(
            string provider,
            string agentType,
            AgentOptions? options = null,
            Dictionary<string, string>? config = null,
            string? projectId = null)
        {
            var trackingLogger = _loggerFactory.CreateLogger<TrackedLlmProvider>();
            // A copy: the default options are shared by every Kobold (TASK-302 sets the turns a plan step is allowed)
            var agentOptions = (options ?? _defaultOptions)?.Clone() ?? new AgentOptions();
            agentOptions.MaxIterationsPerStep = _koboldLairConfig.Planning.IterationsPerStep;
            // The conversation sent on each call fits the model's context window (TASK-327, Birko TASK-1105); a budget the
            // caller set stands
            if (agentOptions.MaxConversationCharacters == 0)
                agentOptions.MaxConversationCharacters = ConversationBudget.CharactersFor(config ?? _defaultConfig, _koboldLairConfig.Limits);
            var agent = KoboldLairAgentFactory.Create(
                provider,
                _koboldLairConfig,
                agentOptions,
                config ?? _defaultConfig,
                agentType,
                _rateLimiter,
                _costTracker,
                trackingLogger,
                projectId
            );

            var logger = _loggerFactory.CreateLogger<KoboldModel>();
            var kobold = new KoboldModel(agent, agentType, logger);
            kobold.SetRunEventSource(_runEventSource); // per-run telemetry (TASK-037); null = headless
            _kobolds.TryAdd(kobold.Id, kobold);
            
            logger.LogInformation("Created Kobold {KoboldId} with agent type {AgentType} using provider {Provider} at {Timestamp:o}", 
                kobold.Id.ToString()[..8], agentType, provider, DateTime.UtcNow);

            return kobold;
        }

        /// <summary>
        /// Gets a Kobold by its ID
        /// </summary>
        public KoboldModel? GetKobold(Guid koboldId)
        {
            _kobolds.TryGetValue(koboldId, out var kobold);
            return kobold;
        }

        /// <summary>
        /// Gets all Kobolds
        /// </summary>
        public IReadOnlyCollection<KoboldModel> GetAllKobolds()
        {
            return _kobolds.Values.ToList();
        }

        /// <summary>
        /// Gets Kobolds by status
        /// </summary>
        public IReadOnlyCollection<KoboldModel> GetKoboldsByStatus(KoboldStatus status)
        {
            return _kobolds.Values
                .Where(k => k.Status == status)
                .ToList();
        }

        /// <summary>
        /// Gets all unassigned Kobolds
        /// </summary>
        public IReadOnlyCollection<KoboldModel> GetUnassignedKobolds()
        {
            return GetKoboldsByStatus(KoboldStatus.Unassigned);
        }

        /// <summary>
        /// Gets all working Kobolds
        /// </summary>
        public IReadOnlyCollection<KoboldModel> GetWorkingKobolds()
        {
            return GetKoboldsByStatus(KoboldStatus.Working);
        }

        /// <summary>
        /// Gets working Kobolds that have exceeded the specified timeout duration.
        /// Uses LastLlmResponseAt for more accurate timeout detection - only considers
        /// a Kobold stuck if it hasn't received an LLM response within the timeout period.
        /// </summary>
        /// <param name="timeout">Maximum allowed idle duration (time since last LLM response)</param>
        /// <returns>List of stuck Kobolds with their idle duration</returns>
        public IReadOnlyCollection<(KoboldModel Kobold, TimeSpan WorkingDuration)> GetStuckKobolds(TimeSpan timeout)
        {
            var now = DateTime.UtcNow;
            return _kobolds.Values
                .Where(k => k.Status == KoboldStatus.Working)
                .Select(k => {
                    // Use LastLlmResponseAt if available (more accurate), otherwise fall back to StartedAt
                    var lastActivity = k.LastLlmResponseAt ?? k.StartedAt;
                    var idleDuration = lastActivity.HasValue ? now - lastActivity.Value : TimeSpan.Zero;
                    return (Kobold: k, WorkingDuration: idleDuration);
                })
                .Where(x => x.WorkingDuration > timeout)
                .ToList();
        }

        /// <summary>
        /// Gets Kobold assigned to a specific task
        /// </summary>
        public KoboldModel? GetKoboldByTaskId(Guid taskId)
        {
            return _kobolds.Values.FirstOrDefault(k => k.TaskId == taskId);
        }

        /// <summary>
        /// Gets Kobolds by agent type
        /// </summary>
        public IReadOnlyCollection<KoboldModel> GetKoboldsByType(string agentType)
        {
            return _kobolds.Values
                .Where(k => k.AgentType.Equals(agentType, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        /// <summary>
        /// Gets the count of active kobolds (assigned or working) for a specific project
        /// </summary>
        public int GetActiveKoboldCountForProject(string? projectId)
        {
            if (string.IsNullOrEmpty(projectId))
            {
                return 0;
            }

            return _kobolds.Values
                .Count(k => k.ProjectId == projectId &&
                           (k.Status == KoboldStatus.Assigned || k.Status == KoboldStatus.Working));
        }

        /// <summary>
        /// A place under a project's Kobold limit, held from the check until its Kobold is assigned, which then counts by
        /// itself. Disposing it gives back a place no Kobold took.
        /// </summary>
        public sealed class KoboldPlace : IDisposable
        {
            private readonly KoboldFactory _factory;
            private readonly string? _projectId;
            private bool _held = true;

            internal KoboldPlace(KoboldFactory factory, string? projectId)
            {
                _factory = factory;
                _projectId = projectId;
            }

            /// <summary>Assigns the Kobold and gives the place back as one step, so it is never counted twice.</summary>
            public void Fill(Action assign)
            {
                lock (_factory._placeGate)
                {
                    assign();
                    Dispose();
                }
            }

            public void Dispose()
            {
                lock (_factory._placeGate)
                {
                    if (!_held)
                        return;
                    _held = false;
                    if (!string.IsNullOrEmpty(_projectId) && --_factory._reservedPlaces[_projectId] == 0)
                        _factory._reservedPlaces.Remove(_projectId);
                }
            }
        }

        /// <summary>
        /// Takes a place for a new Kobold of the project, or null when its limit is reached (TASK-378). Tasks starting
        /// together each passed <see cref="CanCreateKoboldForProject"/> before any of their Kobolds counted.
        /// </summary>
        public KoboldPlace? TryReservePlace(string? projectId)
        {
            lock (_placeGate)
            {
                if (!CanCreateKoboldForProject(projectId))
                    return null;
                if (!string.IsNullOrEmpty(projectId))
                    _reservedPlaces[projectId] = _reservedPlaces.GetValueOrDefault(projectId) + 1;
                return new KoboldPlace(this, projectId);
            }
        }

        /// <summary>
        /// Checks if a new kobold can be created for the specified project based on the parallel limit; to create one, take
        /// its place with <see cref="TryReservePlace"/>
        /// </summary>
        public bool CanCreateKoboldForProject(string? projectId)
        {
            int currentCount;
            lock (_placeGate)
                currentCount = GetActiveKoboldCountForProject(projectId)
                               + (string.IsNullOrEmpty(projectId) ? 0 : _reservedPlaces.GetValueOrDefault(projectId));
            var maxAllowed = AgentLimitResolver.GetMaxParallel(_projectRepository, _koboldLairConfig.Limits, projectId, "kobold");

            if (currentCount >= maxAllowed)
            {
                var activeKobolds = _kobolds.Values
                    .Where(k => k.ProjectId == projectId &&
                               (k.Status == KoboldStatus.Assigned || k.Status == KoboldStatus.Working))
                    .Select(k => $"{k.Id.ToString()[..8]}({k.Status},{k.AgentType})")
                    .ToList();
                var logger = _loggerFactory.CreateLogger<KoboldFactory>();
                logger.LogDebug(
                    "Kobold parallel limit reached for project {ProjectId}: {Current}/{Max} active. Kobolds: [{ActiveList}]. Total in registry: {Total}",
                    projectId, currentCount, maxAllowed,
                    activeKobolds.Count > 0 ? string.Join(", ", activeKobolds) : "none",
                    _kobolds.Count);
            }

            return currentCount < maxAllowed;
        }

        /// <summary>
        /// Removes a Kobold from the registry
        /// </summary>
        public bool RemoveKobold(Guid koboldId)
        {
            return _kobolds.TryRemove(koboldId, out _);
        }

        /// <summary>
        /// Removes all done Kobolds from the registry
        /// </summary>
        public int CleanupDoneKobolds()
        {
            var doneKobolds = GetKoboldsByStatus(KoboldStatus.Done);
            int removed = 0;

            foreach (var kobold in doneKobolds)
            {
                if (RemoveKobold(kobold.Id))
                {
                    removed++;
                }
            }

            return removed;
        }

        /// <summary>
        /// Gets statistics about Kobolds
        /// </summary>
        public KoboldStatistics GetStatistics() => GetStatistics(_ => true);

        /// <summary>The same, counting only the Kobolds <paramref name="counted"/> takes.</summary>
        public KoboldStatistics GetStatistics(Func<Kobold, bool> counted)
        {
            var allKobolds = _kobolds.Values.Where(counted).ToList();

            return new KoboldStatistics
            {
                Total = allKobolds.Count,
                Unassigned = allKobolds.Count(k => k.Status == KoboldStatus.Unassigned),
                Assigned = allKobolds.Count(k => k.Status == KoboldStatus.Assigned),
                Working = allKobolds.Count(k => k.Status == KoboldStatus.Working),
                Done = allKobolds.Count(k => k.Status == KoboldStatus.Done),
                Failed = allKobolds.Count(k => k.Status == KoboldStatus.Failed),
                ByAgentType = allKobolds
                    .GroupBy(k => k.AgentType)
                    .ToDictionary(g => g.Key, g => g.Count())
            };
        }

        /// <summary>
        /// Clears all Kobolds from the registry
        /// </summary>
        public void Clear()
        {
            _kobolds.Clear();
        }
    }
}
