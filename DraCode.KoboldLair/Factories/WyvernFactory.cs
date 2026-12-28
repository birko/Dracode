using Birko.VersionControl.Git;
using Birko.AI;
using Birko.AI.Resilience.Services;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Factories
{
    /// <summary>
    /// Factory for creating and managing Wyvern instances.
    /// One Wyvern per project - reads specifications and creates organized tasks.
    /// </summary>
    public class WyvernFactory
    {
        private readonly Dictionary<string, Wyvern> _Wyverns;
        private readonly Dictionary<string, string?> _wyvernProjectIds; // Maps wyvern name to project ID
        private readonly object _lock = new object();

        private readonly ProviderConfigurationService _providerConfigService;
        private readonly IProjectRepository _projectRepository;
        private readonly KoboldLairConfiguration _koboldLairConfig;
        private readonly GitService? _gitService;
        private readonly ITaskRepository? _taskRepository;
        private readonly AgentOptions _defaultOptions;
        private readonly ILoggerFactory? _loggerFactory;
        private readonly ProviderRateLimiter? _rateLimiter;
        private readonly CostTrackingService? _costTracker;

        public WyvernFactory(
            ProviderConfigurationService providerConfigService,
            IProjectRepository projectRepository,
            KoboldLairConfiguration koboldLairConfig,
            AgentOptions? defaultOptions = null,
            GitService? gitService = null,
            ILoggerFactory? loggerFactory = null,
            ITaskRepository? taskRepository = null,
            ProviderRateLimiter? rateLimiter = null,
            CostTrackingService? costTracker = null)
        {
            _rateLimiter = rateLimiter;
            _costTracker = costTracker;
            _Wyverns = new Dictionary<string, Wyvern>(StringComparer.OrdinalIgnoreCase);
            _wyvernProjectIds = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            _providerConfigService = providerConfigService;
            _projectRepository = projectRepository;
            _koboldLairConfig = koboldLairConfig;
            _gitService = gitService;
            _taskRepository = taskRepository;
            _defaultOptions = defaultOptions ?? new AgentOptions { WorkingDirectory = "./workspace", Verbose = false };
            _loggerFactory = loggerFactory;
        }

        /// <summary>
        /// Creates a new Wyvern for a project
        /// </summary>
        /// <param name="projectName">Name of the project</param>
        /// <param name="specificationPath">Path to the specification file</param>
        /// <param name="outputPath">Output path for task files</param>
        /// <param name="wyvernProvider">Optional override for Wyvern provider</param>
        /// <param name="wyvernModel">Optional override for Wyvern model</param>
        /// <param name="wyrmProvider">Optional override for Wyrm provider</param>
        /// <param name="wyrmModel">Optional override for Wyrm model</param>
        /// <param name="projectId">Optional project identifier for resource limiting</param>
        /// <summary>Tests only: the analyzer's model for every Wyvern this factory creates, instead of a configured provider.</summary>
        internal Func<Birko.AI.Providers.ILlmProvider>? AnalyzerProviderOverride { get; set; }

        /// <summary>A project's decisions, for its overseer's <c>project_decisions</c> tool (TASK-204); null leaves the tool out.</summary>
        public Func<string, Task<IReadOnlyList<Models.Tasks.PendingDecision>>>? ProjectDecisions { get; set; }

        /// <summary>Whether a project uses the lifecycle layer, by id (TASK-214); set by the project service.</summary>
        public Func<string, bool>? ProjectLifecycle { get; set; }

        public Wyvern CreateWyvern(
            string projectName,
            string specificationPath,
            string outputPath = "./tasks",
            string? wyvernProvider = null,
            string? wyvernModel = null,
            string? wyrmProvider = null,
            string? wyrmModel = null,
            string? projectId = null,
            string? workspaceScanPath = null,
            bool featureBranches = true)
        {
            lock (_lock)
            {
                // Check if wyvern already exists (also check sanitized name match)
                var existingWyvern = GetWyvernInternal(projectName);
                if (existingWyvern != null)
                {
                    throw new InvalidOperationException($"Wyvern already exists for project: {projectName}");
                }

                // Get Wyvern provider settings
                string effectiveWyvernProvider;
                Dictionary<string, string> wyvernConfig;
                AgentOptions wyvernOptions;

                // Set working directory to workspace subfolder
                var workspacePath = Path.Combine(outputPath, "workspace");
                (effectiveWyvernProvider, wyvernConfig, wyvernOptions) = _providerConfigService.GetProviderSettingsForAgent("wyvern", workspacePath);
                if (wyvernProvider != null)
                {
                    // A project override is a provider *name* (e.g. "pi-zai"): resolve it to its factory type and
                    // its own config (key, base URL, endpoint settings) — TASK-089.
                    (effectiveWyvernProvider, wyvernConfig, _) = _providerConfigService.GetProviderSettingsByName(wyvernProvider, workspacePath);
                    if (wyvernModel != null)
                    {
                        wyvernConfig["model"] = wyvernModel;
                    }
                }

                // Get Wyrm provider settings (separate from Wyvern)
                string effectiveWyrmProvider;
                Dictionary<string, string> wyrmConfig;
                AgentOptions wyrmOptions;

                // Set working directory to workspace subfolder
                (effectiveWyrmProvider, wyrmConfig, wyrmOptions) = _providerConfigService.GetProviderSettingsForAgent("wyrm", workspacePath);
                if (wyrmProvider != null)
                {
                    // Same name → type resolution as the Wyvern override above (TASK-089).
                    (effectiveWyrmProvider, wyrmConfig, _) = _providerConfigService.GetProviderSettingsByName(wyrmProvider, workspacePath);
                    if (wyrmModel != null)
                    {
                        wyrmConfig["model"] = wyrmModel;
                    }
                }

                // The overseer reads the whole project folder, not only the workspace (TASK-204)
                wyvernOptions.WorkingDirectory = outputPath;
                var analyzerAgent = AnalyzerProviderOverride is { } scripted
                    ? new WyvernAgent(scripted(), wyvernOptions)
                    : (WyvernAgent)KoboldLairAgentFactory.Create(effectiveWyvernProvider, _koboldLairConfig, wyvernOptions, wyvernConfig, "wyvern",
                        _rateLimiter, _costTracker, _loggerFactory?.CreateLogger<TrackedLlmProvider>(), projectId);
                if (projectId != null && ProjectDecisions is { } decisionsFor)
                    analyzerAgent.UseDecisions(() => decisionsFor(projectId));

                var logger = _loggerFactory?.CreateLogger<Wyvern>();

                var wyvern = new Wyvern(
                    projectName,
                    specificationPath,
                    analyzerAgent,
                    effectiveWyvernProvider,
                    wyvernConfig,
                    wyvernOptions,
                    outputPath,
                    effectiveWyrmProvider,
                    wyrmConfig,
                    wyrmOptions,
                    _gitService,
                    logger,
                    workspaceScanPath
                )
                {
                    TaskRepository = _taskRepository,
                    ProjectId = projectId,
                    FeatureBranches = featureBranches,
                    LifecycleEnabled = projectId != null && ProjectLifecycle is { } lifecycle ? () => lifecycle(projectId) : null
                };

                _Wyverns[projectName] = wyvern;
                _wyvernProjectIds[projectName] = projectId ?? projectName;

                return wyvern;
            }
        }

        /// <summary>
        /// Gets the count of active wyverns for a specific project
        /// </summary>
        public int GetActiveWyvernCountForProject(string? projectId)
        {
            lock (_lock)
            {
                return _wyvernProjectIds.Count(kvp => kvp.Value == projectId);
            }
        }

        /// <summary>
        /// Checks if a new wyvern can be created for the specified project based on the parallel limit
        /// </summary>
        public bool CanCreateWyvernForProject(string? projectId)
        {
            var currentCount = GetActiveWyvernCountForProject(projectId);
            var maxAllowed = AgentLimitResolver.GetMaxParallel(_projectRepository, _koboldLairConfig.Limits, projectId, "wyvern");
            return currentCount < maxAllowed;
        }

        /// <summary>
        /// Gets an existing Wyvern by project name (also matches sanitized folder name)
        /// </summary>
        public Wyvern? GetWyvern(string projectName)
        {
            lock (_lock)
            {
                return GetWyvernInternal(projectName);
            }
        }

        /// <summary>
        /// Internal lookup without locking (must be called within lock)
        /// </summary>
        private Wyvern? GetWyvernInternal(string projectName)
        {
            // First try direct lookup (case-insensitive due to StringComparer)
            if (_Wyverns.TryGetValue(projectName, out var wyvern))
                return wyvern;

            // Also try matching against sanitized version of stored names
            // This handles the case where folder name (sanitized) is used for lookup
            // but the wyvern was stored with its original name
            var sanitizedSearchName = SanitizeProjectName(projectName);
            return _Wyverns.FirstOrDefault(kvp =>
                SanitizeProjectName(kvp.Key).Equals(sanitizedSearchName, StringComparison.OrdinalIgnoreCase)).Value;
        }

        /// <summary>
        /// Sanitizes project name for comparison (matches ProjectService.SanitizeProjectName)
        /// </summary>
        private static string SanitizeProjectName(string projectName)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            var sanitized = string.Join("_", projectName.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));
            return sanitized.Trim().Replace(" ", "-").ToLowerInvariant();
        }

        /// <summary>
        /// Gets all Wyverns
        /// </summary>
        public IEnumerable<Wyvern> GetAllWyverns()
        {
            lock (_lock)
            {
                return _Wyverns.Values.ToList();
            }
        }

        /// <summary>
        /// Removes a Wyvern
        /// </summary>
        public bool RemoveWyvern(string projectName)
        {
            lock (_lock)
            {
                // Find the actual key (may be different casing or sanitized form)
                var actualKey = FindActualKey(projectName);
                if (actualKey == null)
                    return false;

                _wyvernProjectIds.Remove(actualKey);
                return _Wyverns.Remove(actualKey);
            }
        }

        /// <summary>
        /// Finds the actual key in the dictionary that matches the given project name
        /// </summary>
        private string? FindActualKey(string projectName)
        {
            // First try direct lookup
            if (_Wyverns.ContainsKey(projectName))
                return projectName;

            // Try to find key with matching sanitized name
            var sanitizedSearchName = SanitizeProjectName(projectName);
            return _Wyverns.Keys.FirstOrDefault(key =>
                SanitizeProjectName(key).Equals(sanitizedSearchName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Total number of Wyverns
        /// </summary>
        public int TotalWyverns
        {
            get
            {
                lock (_lock)
                {
                    return _Wyverns.Count;
                }
            }
        }
    }
}