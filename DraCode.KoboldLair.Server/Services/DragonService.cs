using Birko.VersionControl.Git;
using System.Collections.Concurrent;
using Birko.AI.Resilience.Services;
using System.Net.WebSockets;
using Birko.Communication.WebSocket.Messaging;
using System.Text;
using System.Text.Json;
using Birko.AI;
using Birko.AI.Agents;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.SubAgents;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Auth;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// Represents a stored message for session replay on reconnect
    /// </summary>
    public record SessionMessage(string MessageId, string Type, Dictionary<string, object> Data, DateTime Timestamp);

    /// <summary>
    /// Tracks session state including agents and message history
    /// </summary>
    public class DragonSession
    {
        internal readonly object _historyLock = new object();

        /// <summary>The tools Dragon and its council ran in the reply being written (TASK-234).</summary>
        public DraCode.KoboldLair.Services.TurnLedger Ledger { get; } = new();

        public string SessionId { get; init; } = "";

        /// <summary>
        /// Stable `sub` of the authenticated caller who owns this session (FEATURE-019 D8/D9).
        /// Projects created in this session are owned by this `sub`. Defaults to the loopback-dev
        /// owner (<see cref="DragonService.LoopbackOwnerSub"/>) when no per-user identity is present.
        /// </summary>
        public string OwnerSub { get; set; } = "";

        /// <summary>
        /// True when the caller carries the view-all/admin permission (`view_all` or `*`).
        /// Admins (incl. the loopback-dev principal) see every project, not just their own.
        /// </summary>
        public bool IsAdmin { get; set; }

        /// <summary>
        /// The permissions the caller holds, none unless said; <c>*</c> is every one. What the council and the socket's own
        /// messages may change is checked against them on each use (TASK-361).
        /// </summary>
        public IReadOnlyCollection<string> Permissions { get; set; } = [];

        public bool Has(string permission) => Permissions.Contains(permission) || Permissions.Contains("*");

        /// <summary>
        /// The new folders this session's Sage was given for a specification (TASK-360). Until its project is registered a
        /// folder belongs to nobody, so this is how the session knows its own from another session's.
        /// </summary>
        internal ConcurrentDictionary<string, bool> NewFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

        public DragonAgent? Dragon { get; set; }
        public SageAgent? Sage { get; set; }
        public SeekerAgent? Seeker { get; set; }
        public SentinelAgent? Sentinel { get; set; }
        public WardenAgent? Warden { get; set; }
        public KeeperAgent? Keeper { get; set; }
        public DateTime LastActivity { get; set; } = DateTime.UtcNow;
        public List<SessionMessage> MessageHistory { get; } = new();
        public string? LastMessageId { get; set; }
        public string? CurrentProjectFolder { get; set; }

        /// <summary>
        /// The session follows the user's home conversation (TASK-149, <c>select_home</c>): Dragon with no project
        /// selected. Its messages are saved under the owner, wherever <see cref="CurrentProjectFolder"/> points — a project
        /// the home chat creates moves that folder, and its conversation stays at home.
        /// </summary>
        public bool Home { get; set; }

        /// <summary>
        /// The client opened this session's project itself (<c>select_project</c>: the web workspace). Such a session keeps
        /// that project when Dragon loads another one from the chat; the client is offered the other project instead
        /// (<c>project_switch_offered</c>, TASK-190). A session no client selected for keeps the chat-driven switch.
        /// </summary>
        public bool SelectedByClient { get; set; }

        /// <summary>
        /// Dragon switched project from the chat (its spec tool loaded another project): after the reply that announced
        /// it, Dragon's LLM context is rebuilt from the new project's conversation
        /// (<see cref="DragonService.ApplyPendingContextReset"/>, TASK-180), so the old project's exchange does not leak.
        /// </summary>
        public bool PendingContextReset { get; set; }

        /// <summary>
        /// Tracks whether a streaming response was sent during the current request.
        /// Reset before each request, set to true when assistant_final callback fires.
        /// </summary>
        public bool StreamingResponseSent { get; set; }

        /// <summary>
        /// Tracks whether the welcome message has been sent to the client.
        /// Welcome is only sent after client sends client_ready to prevent race conditions.
        /// </summary>
        public bool WelcomeSent { get; set; }

        /// <summary>
        /// Saves the message history to a JSON file in the project folder.
        /// Thread-safe: takes snapshot under lock to prevent race conditions.
        /// </summary>
        public async Task SaveHistoryToFileAsync(string projectFolder, ILogger? logger = null)
        {
            try
            {
                if (!Directory.Exists(projectFolder))
                {
                    Directory.CreateDirectory(projectFolder);
                }

                var historyPath = Path.Combine(projectFolder, "dragon-history.json");
                
                // Take snapshot under lock to prevent race conditions
                List<SessionMessage> messagesToSave;
                lock (_historyLock)
                {
                    // Prune to last 100 messages before saving
                    messagesToSave = MessageHistory.Count > 100 
                        ? MessageHistory.Skip(MessageHistory.Count - 100).ToList() 
                        : new List<SessionMessage>(MessageHistory);
                }

                // Serialize and write outside lock
                var json = JsonSerializer.Serialize(messagesToSave, new JsonSerializerOptions 
                { 
                    WriteIndented = true 
                });
                
                await File.WriteAllTextAsync(historyPath, json);
                logger?.LogDebug("Saved Dragon history for session {SessionId} to {Path}", SessionId, historyPath);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed to save Dragon history for session {SessionId}", SessionId);
            }
        }

        /// <summary>
        /// Loads message history from a JSON file in the project folder.
        /// </summary>
        public static async Task<List<SessionMessage>?> LoadHistoryFromFileAsync(string projectFolder, ILogger? logger = null)
        {
            try
            {
                var historyPath = Path.Combine(projectFolder, "dragon-history.json");
                if (!File.Exists(historyPath))
                {
                    return null;
                }

                var json = await File.ReadAllTextAsync(historyPath);
                var messages = JsonSerializer.Deserialize<List<SessionMessage>>(json);
                
                logger?.LogDebug("Loaded {Count} messages from Dragon history at {Path}", messages?.Count ?? 0, historyPath);
                return messages;
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed to load Dragon history from {Path}", projectFolder);
                return null;
            }
        }
    }

    /// <summary>
    /// Service for handling Dragon agent interactions via WebSocket.
    /// Dragon coordinates the Dragon Council (Sage, Seeker, Sentinel, Warden, Keeper).
    /// </summary>
    public class DragonService : IDisposable
    {
        // Cached JsonSerializerOptions to avoid reflection overhead on every message
        private static readonly JsonSerializerOptions s_readOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        /// <summary>How long a project switch waits for the session's running Dragon request.</summary>
        private static readonly TimeSpan s_switchWait = TimeSpan.FromMinutes(5);

        private static readonly JsonSerializerOptions s_writeOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        /// <summary>
        /// Well-known owner `sub` for the local-dev daemon loopback-bypass principal, which has no
        /// real per-user identity (FEATURE-019 D8/D11). Mirrors the <c>Guid.Empty</c> NameIdentifier
        /// the loopback bypass assigns in Program.cs.
        /// </summary>
        public static readonly string LoopbackOwnerSub = Guid.Empty.ToString();

        private readonly ILogger<DragonService> _logger;
        private readonly ConcurrentDictionary<string, DragonSession> _sessions;

        /// <summary>A live session by id (read by tests).</summary>
        /// <summary>The server-wide decision-gate default (TASK-023), for Keeper's <c>decision_gate</c> status.</summary>
        private DraCode.KoboldLair.Models.Projects.DecisionGatePolicy _decisionGateDefault = new();

        internal DragonSession? GetSession(string sessionId) => _sessions.TryGetValue(sessionId, out var s) ? s : null;

        /// <summary>Adds a session as a connection would (tests of the session's commands).</summary>
        internal void AddSession(DragonSession session) => _sessions[session.SessionId] = session;

        /// <summary>
        /// Whether <paramref name="caller"/> may control the session (TASK-250): an admin (who manages projects as well as
        /// seeing them, TASK-370), or its owner (the local single-user
        /// owner when there is no per-user identity). False for a session that does not exist, and for no caller.
        /// </summary>
        public bool MayControlSession(string sessionId, KoboldCaller? caller) =>
            caller != null && _sessions.TryGetValue(sessionId, out var session)
            && (caller.IsAdmin && caller.Has(KoboldLairPermissionChecker.ManageProjects) || session.OwnerSub == (caller.Sub ?? LoopbackOwnerSub));
        private readonly ConcurrentDictionary<string, WebSocket> _sessionWebSockets;
        private readonly ProviderConfigurationService _providerConfigService;
        private readonly ProjectService _projectService;
        private readonly IProjectRepository _projectRepository;
        private readonly DraCode.KoboldLair.Data.Repositories.IUserRepository? _userRepository;
        private readonly GitService _gitService;
        private readonly KoboldFactory? _koboldFactory;
        private readonly DrakeFactory? _drakeFactory;
        private readonly CostTrackingService? _costTracker;
        private readonly ProviderRateLimiter? _rateLimiter;
        private readonly KoboldPlanService? _planService;
        private readonly string _projectsPath;
        private readonly Timer _cleanupTimer;
        private readonly TimeSpan _sessionTimeout = TimeSpan.FromMinutes(10);
        private readonly int _maxMessageHistory = 100;

        // Request queue for non-blocking Dragon execution
        private readonly DragonRequestQueue _requestQueue;

        /// <summary>The queue Dragon's requests run in: the one a cancel command must reach (TASK-137).</summary>
        public DragonRequestQueue RequestQueue => _requestQueue;
        private readonly ProjectNotificationService? _notificationService;
        private readonly DecisionDesk? _decisionDesk;
        private readonly DraCode.KoboldLair.Data.Repositories.Sql.SqlHistoryRepository? _historyRepository;
        private readonly DraCode.KoboldLair.Services.EventSourcing.SpecificationEventService? _specEventService;
        private bool _disposed;

        public DragonService(
            ILogger<DragonService> logger,
            ProviderConfigurationService providerConfigService,
            ProjectService projectService,
            IProjectRepository projectRepository,
            GitService gitService,
            KoboldLairConfiguration config,
            KoboldFactory? koboldFactory = null,
            DrakeFactory? drakeFactory = null,
            KoboldPlanService? planService = null,
            int maxConcurrentDragonRequests = 5,
            ProjectNotificationService? notificationService = null,
            DraCode.KoboldLair.Data.Repositories.Sql.SqlHistoryRepository? historyRepository = null,
            DraCode.KoboldLair.Services.EventSourcing.SpecificationEventService? specEventService = null,
            DraCode.KoboldLair.Data.Repositories.IUserRepository? userRepository = null,
            CostTrackingService? costTracker = null,
            ProviderRateLimiter? rateLimiter = null,
            DecisionDesk? decisionDesk = null)
        {
            _decisionDesk = decisionDesk;
            _costTracker = costTracker;
            _rateLimiter = rateLimiter;
            _logger = logger;
            _sessions = new ConcurrentDictionary<string, DragonSession>();
            _sessionWebSockets = new ConcurrentDictionary<string, WebSocket>();
            _providerConfigService = providerConfigService;
            _projectService = projectService;
            _projectRepository = projectRepository;
            _userRepository = userRepository;
            _gitService = gitService;
            _koboldFactory = koboldFactory;
            _drakeFactory = drakeFactory;
            _planService = planService;
            _notificationService = notificationService;
            _historyRepository = historyRepository;
            _specEventService = specEventService;
            _projectsPath = config.ProjectsPath ?? "./projects";

            // Initialize the request queue for non-blocking execution
            _requestQueue = new DragonRequestQueue(logger, maxConcurrentDragonRequests,
                config.Limits?.DragonRequestTimeoutSeconds ?? 600);
            _decisionGateDefault = config.DecisionGate ?? new();

            // Subscribe to real-time notification events for push to active sessions
            if (_notificationService != null)
            {
                _notificationService.OnNotification += OnProjectNotificationReceived;
            }

            _projectService.Cleared += OnProjectCleared;

            _cleanupTimer = new Timer(CleanupExpiredSessions, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        }

        /// <summary>
        /// Gets statistics about the Dragon service and request queue
        /// </summary>
        public DragonServiceStatistics GetStatistics()
        {
            return new DragonServiceStatistics
            {
                ActiveSessions = _sessions.Count,
                QueueStatistics = _requestQueue.GetStatistics()
            };
        }

        /// <summary>
        /// Statistics for the Dragon service
        /// </summary>
        public class DragonServiceStatistics
        {
            public int ActiveSessions { get; init; }
            public QueueStatistics QueueStatistics { get; init; } = new();
        }

        private void CleanupExpiredSessions(object? state)
        {
            var expiredSessions = _sessions
                .Where(kvp => DateTime.UtcNow - kvp.Value.LastActivity > _sessionTimeout)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var sessionId in expiredSessions)
            {
                if (_sessions.TryRemove(sessionId, out var session))
                {
                    _logger.LogInformation("Cleaned up expired session: {SessionId}", sessionId);
                }
                // A reply still running for it stops: nobody is listening any more (TASK-249)
                _ = _requestQueue.EndSessionAsync(sessionId);
                _sessionWebSockets.TryRemove(sessionId, out _);
            }
        }

        /// <summary>
        /// Handles real-time notification events by pushing to all active Dragon sessions
        /// viewing the affected project.
        /// </summary>
        private void OnProjectNotificationReceived(string projectName, ProjectNotification notification)
        {
            // A decision reaches every session whose user can see the project (FEATURE-030 D2); anything else only the
            // sessions viewing it
            var isDecision = notification.Type is PendingDecisionNotification.RequiredType or PendingDecisionNotification.ResolvedType;
            foreach (var kvp in _sessions)
            {
                var session = kvp.Value;
                if (isDecision)
                {
                    if (!GetVisibleProjects(session).Any(p => p.Name == projectName))
                        continue;
                }
                else
                {
                    if (string.IsNullOrEmpty(session.CurrentProjectFolder))
                        continue;

                    // Match by project folder name
                    var folderName = Path.GetFileName(session.CurrentProjectFolder);
                    var sanitizedProjectName = projectName.ToLowerInvariant().Replace(" ", "-");
                    if (!string.Equals(folderName, sanitizedProjectName, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(folderName, projectName, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                // Get the WebSocket for this session
                if (!_sessionWebSockets.TryGetValue(kvp.Key, out var webSocket))
                    continue;

                if (webSocket.State != System.Net.WebSockets.WebSocketState.Open)
                    continue;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await SendTrackedMessageAsync(webSocket, session, "project_notification", new
                        {
                            type = "project_notification",
                            notificationType = notification.Type,
                            sessionId = session.SessionId,
                            projectName,
                            message = notification.Message,
                            metadata = notification.Metadata,
                            timestamp = notification.CreatedAt
                        });
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to push notification to session {SessionId}", session.SessionId);
                    }
                });
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                if (_notificationService != null)
                {
                    _notificationService.OnNotification -= OnProjectNotificationReceived;
                }
                _cleanupTimer.Dispose();
                _requestQueue?.Dispose();
                _disposed = true;
            }
        }

        /// <summary>Why this session's caller may not run a council tool with this action, or null when they may (TASK-361).</summary>
        private static string? Refusal(DragonSession session, string tool, string? action) =>
            CouncilPermissions.NeededFor(tool, action) is { } needed && !session.Has(needed) ? CouncilPermissions.Refusal(needed) : null;

        public async Task HandleWebSocketAsync(
            WebSocket webSocket,
            int maxMessageBytes,
            string? existingSessionId = null,
            string? ownerSub = null,
            bool isAdmin = false,
            string? ownerName = null,
            string? ownerEmail = null,
            IReadOnlyCollection<string>? permissions = null)
        {
            // Resolve the session owner. When no per-user `sub` is present (e.g. the daemon
            // loopback-dev principal), fall back to the well-known loopback owner (FEATURE-019 D8/D11).
            var resolvedOwner = string.IsNullOrWhiteSpace(ownerSub) ? LoopbackOwnerSub : ownerSub!;

            // Upsert the user record once per connect (async context — avoids sync-over-async in the
            // sync create closures). A row with no projects is harmless. FEATURE-019 D3.
            await UpsertSessionUserAsync(resolvedOwner, ownerName, ownerEmail);

            DragonSession? session = null;
            var isResuming = false;
            string? sessionNotFoundReason = null;

            if (!string.IsNullOrEmpty(existingSessionId))
            {
                // Only its owner resumes a session (TASK-345); anyone else hears what an unknown id hears, an admin too: the
                // session may still be open in its owner's browser, and would run there with the admin's permissions
                if (_sessions.TryGetValue(existingSessionId, out session) && session.OwnerSub == resolvedOwner)
                {
                    if (DateTime.UtcNow - session.LastActivity <= _sessionTimeout)
                    {
                        isResuming = true;
                        session.LastActivity = DateTime.UtcNow;
                        session.IsAdmin = isAdmin;
                        session.Permissions = permissions ?? [];
                        _sessionWebSockets[existingSessionId] = webSocket;
                        _logger.LogInformation("Dragon session resumed: {SessionId}", existingSessionId);
                    }
                    else
                    {
                        _sessions.TryRemove(existingSessionId, out _);
                        session = null;
                        sessionNotFoundReason = "expired";
                    }
                }
                else
                {
                    session = null;
                    sessionNotFoundReason = "not_found";
                }
            }

            if (session == null)
            {
                var sessionId = Guid.NewGuid().ToString();
                session = new DragonSession
                {
                    SessionId = sessionId,
                    OwnerSub = resolvedOwner,
                    IsAdmin = isAdmin,
                    Permissions = permissions ?? []
                };
                _sessions[sessionId] = session;
                _sessionWebSockets[sessionId] = webSocket;
                _logger.LogInformation("Dragon session started: {SessionId}", sessionId);
            }

            var currentSessionId = session.SessionId;

            if (!isResuming && !string.IsNullOrEmpty(existingSessionId) && sessionNotFoundReason != null)
            {
                await SendMessageAsync(webSocket, new
                {
                    type = "session_not_found",
                    requestedSessionId = existingSessionId,
                    newSessionId = currentSessionId,
                    reason = sessionNotFoundReason,
                    timestamp = DateTime.UtcNow
                });
            }

            try
            {
                if (isResuming && session.Dragon != null)
                {
                    _logger.LogInformation("[Dragon] Resuming session {SessionId}", currentSessionId);

                    int messageCount;
                    List<SessionMessage> messagesToReplay;
                    lock (session._historyLock)
                    {
                        messageCount = session.MessageHistory.Count;
                        messagesToReplay = new List<SessionMessage>(session.MessageHistory);
                    }

                    await SendTrackedMessageAsync(webSocket, session, "session_resumed", new
                    {
                        type = "session_resumed",
                        sessionId = currentSessionId,
                        messageCount,
                        timestamp = DateTime.UtcNow
                    });

                    await ReplayAsync(webSocket, currentSessionId, messagesToReplay);
                }
                else
                {
                    // Create all agents for this session
                    try
                    {
                        CreateSessionAgents(session);
                    }
                    catch (Exception ex)
                    {
                        // Without a reply the client only sees the socket close; tell it why (e.g. no usable provider)
                        _logger.LogError(ex, "Could not create the Dragon agents for session {SessionId}", currentSessionId);
                        await SendTrackedMessageAsync(webSocket, session, "error", new
                        {
                            type = "error",
                            errorType = "configuration",
                            sessionId = currentSessionId,
                            message = $"Dragon could not start: {ex.Message}",
                            timestamp = DateTime.UtcNow
                        });
                        try
                        {
                            await webSocket.CloseAsync(WebSocketCloseStatus.InternalServerError, "Dragon could not start", CancellationToken.None);
                        }
                        catch (WebSocketException) { }
                        return;
                    }

                    // Set message callback for Dragon (handles final response)
                    Action<string, string> dragonCallback = (type, content) =>
                    {
                        _logger.LogInformation("[Dragon] [{Type}] {Content}", type, content);
                        if (type == "tool_call" || type == "tool_result" || type == "info" || type == "debug" || type == "warning")
                        {
                            _ = SendThinkingUpdateAsync(webSocket, session, currentSessionId, type, content, agentSource: "Dragon");
                        }
                        else if (type == "assistant_stream")
                        {
                            // Forward streaming chunks to client in real-time
                            _ = SendStreamingChunkAsync(webSocket, session, currentSessionId, content);
                        }
                        else if (type == "assistant_final")
                        {
                            // Mark that streaming occurred - final message will be sent by HandleMessageAsync
                            // to avoid fire-and-forget race conditions where SendStreamCompleteAsync fails
                            // after the fallback check has already been skipped
                            session.StreamingResponseSent = true;
                        }
                    };

                    // Create named callbacks for each council member so the client knows who's working
                    Action<string, string> MakeCouncilCallback(string memberName) => (type, content) =>
                    {
                        _logger.LogDebug("[{Member}] [{Type}] {Content}", memberName, type, content);
                        if (type == "tool_call" || type == "tool_result" || type == "info" || type == "debug" || type == "warning")
                        {
                            _ = SendThinkingUpdateAsync(webSocket, session, currentSessionId, type, content, agentSource: memberName);
                        }
                        else if (type == "assistant_final")
                        {
                            // Forward council member final responses so client knows they're done
                            _ = SendThinkingUpdateAsync(webSocket, session, currentSessionId, type, content, agentSource: memberName);
                        }
                        // Note: assistant_stream is intentionally not forwarded for council members
                    };

                    session.Dragon!.SetMessageCallback(dragonCallback);
                    session.Sage!.SetMessageCallback(MakeCouncilCallback("Sage"));
                    session.Seeker!.SetMessageCallback(MakeCouncilCallback("Seeker"));
                    session.Sentinel!.SetMessageCallback(MakeCouncilCallback("Sentinel"));
                    session.Warden!.SetMessageCallback(MakeCouncilCallback("Warden"));
                    session.Keeper!.SetMessageCallback(MakeCouncilCallback("Keeper"));

                    // Welcome will be sent after client sends client_ready message
                    // This prevents race condition where server sends messages before client is ready
                    _logger.LogInformation("[Dragon] Session initialized, waiting for client_ready...");
                }

                while (webSocket.State == WebSocketState.Open)
                {
                    var received = await webSocket.ReceiveMessageAsync(maxMessageBytes);
                    if (!received.IsMessage)
                    {
                        if (received.Outcome == WebSocketReceiveOutcome.TooBig)
                            _logger.LogWarning("Dragon session {SessionId}: {Reason}; connection closed", currentSessionId, received.CloseDescription);
                        break;
                    }

                    session.LastActivity = DateTime.UtcNow;
                    await HandleMessageAsync(webSocket, session, received.GetText());
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in Dragon WebSocket session {SessionId}", currentSessionId);
            }
            finally
            {
                _sessionWebSockets.TryRemove(currentSessionId, out _);
                _logger.LogInformation("Dragon WebSocket disconnected (session preserved): {SessionId}", currentSessionId);
            }
        }

        /// <summary>
        /// Creates all agents for a session
        /// </summary>
        internal void CreateSessionAgents(DragonSession session)
        {
            var (providerName, config, options) = _providerConfigService.GetProviderSettingsForAgent("dragon");
            // One tracked provider per council member, so usage records tell Dragon, Sage, Seeker, Sentinel, Warden and Keeper apart
            Birko.AI.Providers.ILlmProvider ProviderFor(string agentType) =>
                KoboldLairAgentFactory.CreateLlmProvider(providerName, config, agentType, _rateLimiter, _costTracker, _logger);
            var llmProvider = ProviderFor("dragon");

            // Enable streaming for Dragon (better UX for interactive chat)
            options.EnableStreaming = true;
            options.StreamingFallbackToSync = true;
            // Enable verbose mode so iteration/tool events fire to the thinking indicator
            options.Verbose = true;

            // Every lookup of a project by the council goes through this: the caller's own, found by whole name (TASK-360)
            var projects = ProjectsOf(session);

            // Shared specification dictionary for Sage
            var specifications = new Dictionary<string, Specification>();

            // Create sub-agents
            session.Sage = new SageAgent(
                ProviderFor("sage"),
                options,
                specifications,
                onSpecificationUpdated: path => _projectService.MarkSpecificationModified(path),
                // The history names who approved: the session's person (TASK-233)
                approveProject: name => projects.Find(name) is { } project && _projectService.ApproveProject(project.Id, string.IsNullOrEmpty(session.OwnerSub) ? "Dragon" : session.OwnerSub),
                getProjectFolder: name => ResolveProjectFolder(session, name),
                projectsPath: _projectsPath,
                onProjectLoaded: projectFolder => OnProjectLoadedAsync(session, projectFolder),
                getActiveProjectName: () => GetActiveProjectName(session),
                eventService: _specEventService,
                lifecycleFor: spec => ProjectOf(session, spec)?.LifecycleEnabled ?? false,
                onLedgerChanged: async spec =>
                {
                    if (ProjectOf(session, spec) is { } project)
                        await _projectService.RefreshLifecycleLayerAsync(project);
                },
                // The history tool reads a specification this session has not loaded, among the caller's projects (TASK-226)
                loadSpecification: name => LoadVisibleSpecificationAsync(session, name),
                projects: projects,
                refuse: (tool, action) => Refusal(session, tool, action));

            session.Seeker = new SeekerAgent(
                ProviderFor("seeker"),
                options,
                registerExistingProject: (name, path) =>
                {
                    var projectId = _projectService.RegisterExistingProject(name, path, session.OwnerSub);
                    if (projectId != null)
                    {
                        // Registering answers an existing project of that path or name, whoever's it is (TASK-360)
                        var project = projects.Find(projectId)
                            ?? throw new InvalidOperationException($"the name '{name}' or this path is already used by another project.");
                        if (!string.IsNullOrEmpty(project.Paths.Output))
                            session.CurrentProjectFolder = project.Paths.Output;
                    }
                    return projectId;
                },
                refuse: (tool, action) => Refusal(session, tool, action));

            session.Sentinel = new SentinelAgent(
                ProviderFor("sentinel"),
                _gitService,
                options,
                getProjectFolder: name =>
                {
                    // An imported project's own repository, else its folder; nothing is created for an unknown name
                    if (projects.Find(name) is { } project)
                        return _projectService.ResolveProjectFolder(project);
                    var created = NewFolderFor(name);
                    return session.NewFolders.ContainsKey(created) ? created : null;
                },
                projectsPath: _projectsPath,
                // A merged feature goes into the project's changelog (TASK-216), and is no longer offered for merging (TASK-351)
                onMerged: async (name, branch) =>
                {
                    if (projects.Find(name) is not { } project)
                        return false;
                    _notificationService?.RetireFeatureBranch(project.Name, branch);
                    return await _projectService.RecordMergeInChangelogAsync(project, branch);
                },
                refuse: (tool, action) => Refusal(session, tool, action));

            session.Warden = new WardenAgent(
                ProviderFor("warden"),
                options,
                getProjectStatus: name => GetProjectStatusForRetry(projects, name),
                retryAnalysis: (projectIdOrName) =>
                {
                    var success = projects.Find(projectIdOrName) is { } project && _projectService.RetryAnalysis(project.Id);
                    if (success)
                        _logger.LogInformation("Retry initiated for project: {Project}", projectIdOrName);
                    return success;
                },
                getFailedProjects: () => GetFailedProjects(projects),
                getRunningAgents: () => GetRunningAgents(projects),
                getRunningAgentsForProject: name => GetRunningAgentsForProject(projects, name),
                getGlobalKoboldStats: () => GetKoboldStats(projects),
                retryFailedTaskTool: _drakeFactory != null ? new RetryFailedTaskTool(_drakeFactory, projects) : null,
                setTaskPriorityTool: _drakeFactory != null ? new SetTaskPriorityTool(_drakeFactory, projects) : null,
                setExecutionState: (name, state) => projects.Find(name) is { } project && _projectService.SetExecutionState(project.Id, state),
                getProjectsNeedingVerification: () => GetProjectsNeedingVerification(projects),
                retryVerification: name => RetryVerification(projects, name),
                getVerificationStatus: name => GetVerificationStatus(projects, name),
                getVerificationReport: name => GetVerificationReport(projects, name),
                skipVerification: name => SkipVerification(projects, name),
                viewTaskDetailsTool: _drakeFactory != null ? new ViewTaskDetailsTool(_drakeFactory, projects, _projectService.ProjectsPath, _planService) : null,
                projectProgressTool: _drakeFactory != null ? new ProjectProgressTool(_drakeFactory, projects, _projectService.ProjectsPath) : null,
                viewWorkspaceTool: new ViewWorkspaceTool(projects, _projectService.ProjectsPath),
                notificationsTool: _notificationService != null ? new NotificationsTool(
                    getPendingNotifications: projectName =>
                    {
                        var project = projects.Find(projectName) ?? throw new InvalidOperationException($"project '{projectName}' not found.");
                        var notifications = _notificationService.GetPendingNotifications(project.Name);
                        return notifications.Select(n => new NotificationInfo
                        {
                            Id = n.Id,
                            Type = n.Type,
                            Message = n.Message,
                            Metadata = n.Metadata,
                            CreatedAt = n.CreatedAt
                        }).ToList();
                    },
                    markAsRead: (projectName, ids) =>
                    {
                        var project = projects.Find(projectName) ?? throw new InvalidOperationException($"project '{projectName}' not found.");
                        if (!MayChange(session, project))
                            throw new InvalidOperationException("only the project's owner, or someone who manages projects, can dismiss its notifications.");
                        _notificationService.MarkAsRead(project.Name, ids);
                    },
                    getAllPendingCounts: () =>
                    {
                        return projects.All
                            .Select(p => (p.Name, Count: _notificationService.GetPendingNotifications(p.Name).Count))
                            .Where(x => x.Count > 0)
                            .ToList();
                    }
                ) : null,
                viewAnalysisTool: new ViewAnalysisTool(
                    getProjectFolder: projectNameOrId => projects.Find(projectNameOrId)?.Paths.Output,
                    getAllProjects: () => GetVisibleProjects(session).Select(p => (p.Id, p.Name)).ToList()
                ),
                batchTaskTool: _drakeFactory != null ? new BatchTaskTool(_drakeFactory, projects) : null,
                pendingDecisionsTool: _decisionDesk != null ? new PendingDecisionsTool(_decisionDesk, () => VisibleProjectRefs(session)) : null,
                cancelTaskTool: _drakeFactory != null
                    ? new CancelTaskTool(_drakeFactory, projects)
                    : null,
                refuse: (tool, action) => Refusal(session, tool, action));

            // How projects and the server are set up is Keeper's; the work going on in them is Warden's (TASK-307)
            session.Keeper = new KeeperAgent(
                ProviderFor("keeper"),
                options,
                getProjectConfig: idOrName => AgentConfigurationTool.Resolve(GetVisibleProjects(session), idOrName),
                getAllProjects: () => GetVisibleProjects(session).Select(p => (p.Id, p.Name)).ToList(),
                setAgentEnabled: async (id, type, enabled) =>
                {
                    await _projectRepository.SetAgentEnabledAsync(id, type, enabled);
                    _logger.LogInformation("Agent {Type} {State} for {Project}", type, enabled ? "enabled" : "disabled", id);
                },
                setAgentLimit: async (id, type, limit) =>
                {
                    await _projectRepository.SetAgentLimitAsync(id, type, limit);
                    _logger.LogInformation("Agent {Type} limit set to {Limit} for {Project}", type, limit, id);
                },
                addExternalPath: async (id, path) =>
                {
                    // The repository refuses a path that is not absolute, or a root, and the tool reports why (TASK-122)
                    await _projectRepository.AddAllowedExternalPathAsync(id, path);
                    _logger.LogInformation("External path added for {Project}: {Path}", id, path);

                    // Update Dragon's context if this is the current session's project
                    RefreshDragonContextForProject(session, id);
                },
                removeExternalPath: async (id, path) =>
                {
                    var removed = await _projectRepository.RemoveAllowedExternalPathAsync(id, path);
                    if (removed)
                    {
                        _logger.LogInformation("External path removed for {Project}: {Path}", id, path);

                        // Update Dragon's context if this is the current session's project
                        RefreshDragonContextForProject(session, id);
                    }
                    return removed;
                },
                getExternalPaths: (id) => _projectRepository.GetAllowedExternalPaths(id),
                getSandboxMode: (id) => _projectRepository.GetSandboxMode(id),
                deleteProjectTool: new DeleteProjectTool(
                    getProject: projects.Find,
                    deleteProject: (id, deleteFiles) => _projectService.DeleteProjectAsync(id, deleteFiles),
                    getAllProjects: () => GetVisibleProjects(session).Select(p => (p.Id, p.Name)).ToList()),
                userSettingsTool: new UserSettingsTool(
                    getUserSettings: () => _providerConfigService.GetUserSettings(),
                    setProviderForAgent: (agentType, provider, model) =>
                        _providerConfigService.SetProviderForAgent(agentType, provider, model),
                    setProviderForKoboldAgentType: (agentType, provider, model) =>
                        _providerConfigService.SetProviderForKoboldAgentType(agentType, provider, model),
                    getAvailableProviders: () => _providerConfigService.GetAvailableProviders().Select(p => p.Name).ToList()
                ),
                resetProject: async (name, keepHistory) => projects.Find(name) is { } project
                    ? await _projectService.ResetProjectAsync(project.Id, keepHistory)
                    : (false, $"Project '{name}' not found."),
                viewCostReportTool: _costTracker != null ? new ViewCostReportTool(_costTracker, projects, _rateLimiter) : null,
                lifecycleLayerTool: new LifecycleLayerTool(
                    projects,
                    (id, on) => _projectService.SetLifecycleEnabledAsync(id, on),
                    (id, commits) => _projectService.SetLifecycleCommitsAsync(id, commits)),
                decisionGateTool: new DecisionGateTool(
                    projects,
                    () => _decisionGateDefault,
                    (id, policy) => _projectService.SetDecisionGateAsync(id, policy)),
                previewTool: _projectService.Previews is { } previews
                    ? new PreviewTool(
                        projects,
                        previews)
                    : null,
                refuse: (tool, action) => Refusal(session, tool, action));

            // Create Dragon coordinator with delegation function
            session.Dragon = new DragonAgent(
                llmProvider,
                options,
                getProjects: () => GetProjectInfoListAsync(session),
                delegateToCouncil: (member, task, ct) => DelegateToCouncilAsync(session, member, task, ct));

            // Every tool they run is recorded, so each reply says what it changed (TASK-234)
            session.Dragon.Hooks = session.Ledger.Hooks("Dragon");
            session.Sage.Hooks = session.Ledger.Hooks("Sage");
            session.Seeker.Hooks = session.Ledger.Hooks("Seeker");
            session.Sentinel.Hooks = session.Ledger.Hooks("Sentinel");
            session.Warden.Hooks = session.Ledger.Hooks("Warden");
            session.Keeper.Hooks = session.Ledger.Hooks("Keeper");
        }

        /// <summary>
        /// Resolves the project folder for a given name, preferring the current session's project
        /// or an existing project with a matching name before creating a new folder.
        /// The session's folder is reused only when it is meant for this spec (TASK-186): it has no specification yet (an
        /// imported project waiting for one), or the project there has this name. A folder Dragon merely loaded keeps
        /// its spec, and a new name gets a project of its own. Only the caller's projects are looked at, by whole name
        /// (TASK-347); a name that is another owner's, or a folder already holding a specification, is refused.
        /// </summary>
        /// <exception cref="InvalidOperationException">The name is taken.</exception>
        internal string ResolveProjectFolder(DragonSession session, string name)
        {
            var current = session.CurrentProjectFolder;
            if (!string.IsNullOrEmpty(current) && Directory.Exists(current) && IsFolderFor(current, name))
            {
                _logger.LogInformation("Using session's current project folder: {Folder}", current);
                return current;
            }

            var existing = ProjectsOf(session).Find(name);
            if (existing != null && !string.IsNullOrEmpty(existing.Paths.Output) && Directory.Exists(existing.Paths.Output))
            {
                _logger.LogInformation("Found existing project '{Name}' for folder resolution, using: {Folder}", existing.Name, existing.Paths.Output);
                session.CurrentProjectFolder = existing.Paths.Output;
                return existing.Paths.Output;
            }

            if (SpecificationService.NameProblem(name) is { } problem)
                throw new InvalidOperationException(problem);
            var folder = NewFolderFor(name);
            if (!session.NewFolders.ContainsKey(folder)
                && (FindProjectByFolder(folder) != null || File.Exists(Path.Combine(folder, "specification.md"))
                    || new CallerProjects(_projectService.GetAllProjects, () => true).Find(name) != null))
                throw new InvalidOperationException($"the name '{name}' is already taken; choose another name for the project.");

            _projectService.CreateProjectFolder(name);
            session.NewFolders[folder] = true;
            return folder;
        }

        /// <summary>Where a new project of this name goes, as <see cref="ProjectService.CreateProjectFolder"/> makes it.</summary>
        private string NewFolderFor(string name) => Path.Combine(_projectService.ProjectsPath, SpecificationService.SanitizeProjectName(name));

        /// <summary>
        /// Whether the session may change what is kept for <paramref name="project"/> beside the project itself: its Dragon
        /// conversation and its notifications (TASK-370). Its owner, or one who manages projects; one who only sees every
        /// project talks to Dragon about it, and nothing of that is saved.
        /// </summary>
        private static bool MayChange(DragonSession session, Project project) =>
            project.OwnerId == session.OwnerSub || session.Has(KoboldLairPermissionChecker.ManageProjects);

        /// <summary>The projects the session's person may see, for its council's tools (TASK-360).</summary>
        internal CallerProjects ProjectsOf(DragonSession session) => new(() => GetVisibleProjects(session), () => session.IsAdmin);

        /// <summary>Whether a spec named <paramref name="name"/> belongs in <paramref name="folder"/>.</summary>
        private bool IsFolderFor(string folder, string name)
        {
            if (!File.Exists(Path.Combine(folder, "specification.md")))
                return true;
            var full = Path.GetFullPath(folder);
            var project = _projectService.GetAllProjects().FirstOrDefault(p => !string.IsNullOrEmpty(p.Paths.Output)
                && string.Equals(Path.GetFullPath(p.Paths.Output), full, StringComparison.OrdinalIgnoreCase));
            return project != null && string.Equals(Sanitized(project.Name), Sanitized(name), StringComparison.Ordinal);
        }

        private static string Sanitized(string name) =>
            string.Join("_", name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries))
                .Trim().Replace(" ", "-").ToLowerInvariant();

        /// <summary>
        /// The specification of one of the session's visible projects, by name, with its features (TASK-226); null when
        /// none is visible or it has no specification file.
        /// </summary>
        private async Task<Specification?> LoadVisibleSpecificationAsync(DragonSession session, string name)
        {
            var project = ProjectsOf(session).Find(name);
            var path = project?.Paths.Specification;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return null;
            var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            var spec = new Specification
            {
                Name = project!.Name, FilePath = path, ProjectFolder = folder, ProjectId = project.Id,
                Content = await File.ReadAllTextAsync(path)
            };
            await SpecificationService.LoadFeaturesAsync(spec, folder);
            return spec;
        }

        /// <summary>The project a specification Sage holds belongs to (TASK-214).</summary>
        private Project? ProjectOf(DragonSession session, Specification spec) =>
            _projectService.GetProjectBySpecificationPath(spec.FilePath) ?? ProjectsOf(session).Find(spec.Name);

        /// <summary>
        /// Gets the active project name from the session's current project folder.
        /// </summary>
        private string? GetActiveProjectName(DragonSession session)
        {
            if (string.IsNullOrEmpty(session.CurrentProjectFolder))
                return null;

            // Try to find the project by its output folder
            var allProjects = _projectService.GetAllProjects();
            var project = allProjects.FirstOrDefault(p =>
                !string.IsNullOrEmpty(p.Paths.Output) &&
                string.Equals(p.Paths.Output, session.CurrentProjectFolder, StringComparison.OrdinalIgnoreCase));

            return project?.Name;
        }

        /// <summary>
        /// Called when a project specification is loaded. Sets the session's project folder,
        /// loads conversation history, and returns a brief summary for the Dragon to present.
        /// The folder is the project's own <c>Paths.Output</c> when it is a registered project, the key
        /// <c>select_project</c> uses too, so both routes read and write one conversation (TASK-180).
        /// </summary>
        internal async Task<string?> OnProjectLoadedAsync(DragonSession session, string projectFolder)
        {
            var currentProject = FindProjectByFolder(projectFolder);
            if (currentProject != null)
                projectFolder = currentProject.Paths.Output;

            if (SameFolder(session.CurrentProjectFolder, projectFolder))
                return null; // Already on this project

            // In a workspace the person chose the project: Dragon only reads the other one, and the client is asked
            // whether to open it (TASK-190). Nothing of the session moves until the person agrees.
            if (session.SelectedByClient && !session.Home)
            {
                _logger.LogInformation("Session {SessionId} loaded {Folder} from the chat; it stays on {Current} and offers the switch",
                    session.SessionId, projectFolder, session.CurrentProjectFolder);
                if (currentProject != null)
                    await OfferProjectSwitchAsync(session, currentProject);
                return null;
            }

            var isProjectSwitch = session.CurrentProjectFolder != null;
            session.CurrentProjectFolder = projectFolder;

            // Update Dragon's context with project-specific paths
            if (session.Dragon != null)
            {
                List<string>? allowedPaths = null;
                if (currentProject != null)
                {
                    // Get allowed external paths directly from the project entity
                    allowedPaths = SandboxModes.OutsideFolders(currentProject);
                }

                _logger.LogInformation("Dragon loading project: {ProjectName}, ExternalPaths: {Count}",
                    currentProject?.Name ?? "unknown", allowedPaths?.Count ?? 0);

                // Update Dragon's working directory and allowed external paths
                session.Dragon.UpdateProjectContext(projectFolder, allowedPaths);
                _logger.LogDebug("Updated Dragon context: WorkingDir={Folder}, ExternalPaths={Count}",
                    projectFolder, allowedPaths?.Count ?? 0);
            }

            // At home the conversation is the user's, not the project's: a project Dragon loads from the home chat leaves it
            // as it is (TASK-149). Clearing or loading it here would be saved over the home conversation.
            if (session.Home)
            {
                _logger.LogInformation("Session {SessionId} loaded project {Folder} from the home conversation", session.SessionId, projectFolder);
            }
            else if (isProjectSwitch)
            {
                // Switching between projects - Dragon's context is rebuilt from the new project's conversation after
                // the reply that announced the switch (ApplyPendingContextReset)
                session.PendingContextReset = true;

                // Clear old project's message history
                lock (session._historyLock)
                {
                    session.MessageHistory.Clear();
                }

                _logger.LogInformation("Session {SessionId} switching from previous project to: {Folder}", session.SessionId, projectFolder);
            }
            else
            {
                _logger.LogInformation("Session {SessionId} set initial project folder: {Folder}", session.SessionId, projectFolder);
            }

            try
            {
                var history = await LoadProjectHistoryAsync(projectFolder);
                if (history == null || history.Count == 0)
                    return null;

                // Load history into session for replay/persistence
                lock (session._historyLock)
                {
                    if (session.MessageHistory.Count == 0 && !session.Home)
                    {
                        session.MessageHistory.AddRange(history);
                    }
                }

                // Build a brief summary of the previous conversation
                var userMessages = history
                    .Where(m => m.Type == "user_message" || m.Type == "dragon_message")
                    .ToList();

                var userCount = history.Count(m => m.Type == "user_message");
                var assistantCount = history.Count(m => m.Type == "dragon_message");

                // Extract last few user topics for context
                var recentTopics = history
                    .Where(m => m.Type == "user_message")
                    .TakeLast(3)
                    .Select(m => ExtractMessageContent(m.Data))
                    .Where(c => !string.IsNullOrEmpty(c))
                    .Select(c => c!.Length > 80 ? c[..80] + "..." : c)
                    .ToList();

                var summary = $"📜 **Previous conversation found** ({userCount} user messages, {assistantCount} responses).";
                if (recentTopics.Count > 0)
                {
                    summary += "\nLast topics discussed:\n" + string.Join("\n", recentTopics.Select(t => $"- \"{t}\""));
                }
                summary += "\n\nPlease give the user a brief summary of what was discussed previously and ask how they'd like to continue.";

                _logger.LogInformation("Loaded conversation history for session {SessionId}: {UserCount} user, {AssistantCount} assistant messages",
                    session.SessionId, userCount, assistantCount);

                return summary;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load conversation history for project folder: {Folder}", projectFolder);
                return null;
            }
        }

        /// <summary>The registered project whose folder (<c>Paths.Output</c>) is <paramref name="folder"/>, or null.</summary>
        private Project? FindProjectByFolder(string folder) =>
            _projectService.GetAllProjects().FirstOrDefault(p => !string.IsNullOrEmpty(p.Paths.Output)
                && SameFolder(Path.IsPathRooted(p.Paths.Output) ? p.Paths.Output : Path.Combine(_projectsPath, p.Paths.Output), folder));

        /// <summary>Whether two folder paths name one folder (full paths, no trailing separator, any case).</summary>
        private static bool SameFolder(string? a, string? b) =>
            a != null && b != null && string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A project is being deleted or reset (TASK-368): its notifications in memory go, and the sessions on it let go of its
        /// conversation, which their next message would save again. The home conversation is the person's and stays.
        /// </summary>
        private void OnProjectCleared(ProjectCleared cleared)
        {
            _notificationService?.Forget(cleared.Project.Name);
            if (string.IsNullOrEmpty(cleared.Project.Paths.Output))
                return;
            foreach (var session in _sessions.Values.Where(s => SameFolder(s.CurrentProjectFolder, cleared.Project.Paths.Output)))
            {
                if (cleared.Deleted)
                    session.CurrentProjectFolder = null;
                if (cleared.KeepHistory || session.Home)
                    continue;
                lock (session._historyLock)
                {
                    session.MessageHistory.Clear();
                }
                session.PendingContextReset = true;
            }
        }

        /// <summary>
        /// After a reply: when that request switched project from the chat (<see cref="DragonSession.PendingContextReset"/>),
        /// Dragon's LLM context becomes the new project's conversation — its saved history and the reply that announced
        /// the switch — as <c>select_project</c> builds it (TASK-180). Runs after Dragon's own write-back of the
        /// conversation, which would otherwise put the old project's exchange back.
        /// </summary>
        internal void ApplyPendingContextReset(DragonSession session)
        {
            if (!session.PendingContextReset || session.Dragon == null)
                return;
            session.PendingContextReset = false;
            List<SessionMessage> snapshot;
            lock (session._historyLock)
            {
                snapshot = new List<SessionMessage>(session.MessageHistory);
            }
            session.Dragon.ClearContext();
            session.Dragon.RestoreContext(ConversationFromHistory(snapshot));
            _logger.LogInformation("Session {SessionId}: Dragon's context rebuilt from {Folder}'s conversation ({Count} messages)",
                session.SessionId, session.CurrentProjectFolder, snapshot.Count);
        }

        /// <summary>
        /// Extracts the text content from a SessionMessage's Data object.
        /// </summary>
        /// <summary>
        /// A project's saved conversation, from the store <see cref="TrackMessage"/> writes to: the SQL history table
        /// when there is one, else <c>dragon-history.json</c>. Null when nothing is saved or it cannot be read.
        /// </summary>
        private async Task<List<SessionMessage>?> LoadProjectHistoryAsync(string projectFolder)
        {
            if (_historyRepository == null)
                return await DragonSession.LoadHistoryFromFileAsync(projectFolder, _logger);
            try
            {
                var json = await _historyRepository.LoadHistoryJsonAsync(projectFolder);
                return json == null ? null : JsonSerializer.Deserialize<List<SessionMessage>>(json, s_readOptions);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load Dragon history for {Folder}", projectFolder);
                return null;
            }
        }

        /// <summary>
        /// The user and Dragon turns of a saved conversation as an LLM conversation: it starts with the user and
        /// alternates (consecutive turns of one side are joined, as a history saved before Dragon's replies were kept
        /// holds only the user's), and it ends with Dragon, so the next user message continues it.
        /// </summary>
        public static List<(string Role, string Content)> ConversationFromHistory(IEnumerable<SessionMessage> history)
        {
            var turns = new List<(string Role, string Content)>();
            foreach (var message in history)
            {
                var role = message.Type switch { "user_message" => "user", "dragon_message" => "assistant", _ => null };
                var content = role == null ? null : ExtractMessageContent(message.Data);
                if (role == null || string.IsNullOrWhiteSpace(content))
                    continue;
                if (turns.Count == 0 && role == "assistant")
                    continue;
                if (turns.Count > 0 && turns[^1].Role == role)
                    turns[^1] = (role, turns[^1].Content + "\n\n" + content);
                else
                    turns.Add((role, content));
            }
            if (turns.Count > 0 && turns[^1].Role == "user")
                turns.RemoveAt(turns.Count - 1);
            return turns;
        }

        /// <summary>Sends saved messages again, each marked <c>isReplay</c>, in the order they happened.</summary>
        private async Task ReplayAsync(WebSocket webSocket, string sessionId, IEnumerable<SessionMessage> messages)
        {
            foreach (var msg in messages)
            {
                var replayData = new Dictionary<string, object>(msg.Data)
                {
                    ["type"] = msg.Type,
                    ["messageId"] = msg.MessageId,
                    ["isReplay"] = true,
                    ["sessionId"] = sessionId,
                    ["timestamp"] = msg.Timestamp
                };
                await SendMessageAsync(webSocket, replayData);
            }
        }

        /// <summary>
        /// <c>select_project</c> (TASK-151, FEATURE-026 D12): the client opened a project, and the session follows it.
        /// The project's saved conversation becomes the session history and Dragon's context, Dragon works in the
        /// project's folder, and the client gets <c>project_selected</c> and then that conversation replayed. A request
        /// still running is waited for first, so its reply stays with the project it answers. Only a project the caller
        /// can see; any other id is answered with a <c>project_not_found</c> error. A selected project's conversation
        /// takes the place of the welcome.
        /// </summary>
        private async Task SelectProjectAsync(WebSocket webSocket, DragonSession session, string? projectId)
        {
            var sessionId = session.SessionId;
            var project = string.IsNullOrEmpty(projectId)
                ? null
                : GetVisibleProjects(session).FirstOrDefault(p => p.Id == projectId);
            if (project == null || string.IsNullOrEmpty(project.Paths.Output))
            {
                await SendMessageAsync(webSocket, new
                {
                    type = "error",
                    errorType = "project_not_found",
                    sessionId,
                    projectId,
                    message = "No such project.",
                    timestamp = DateTime.UtcNow
                });
                return;
            }

            if (!await _requestQueue.WaitForSessionIdleAsync(sessionId, s_switchWait))
                _logger.LogWarning("Session {SessionId} switched project while a Dragon request was still running", sessionId);

            var folder = project.Paths.Output;
            var history = await LoadProjectHistoryAsync(folder) ?? new List<SessionMessage>();
            if (history.Count > _maxMessageHistory)
                history = history.Skip(history.Count - _maxMessageHistory).ToList();

            session.CurrentProjectFolder = folder;
            session.Home = false;
            session.SelectedByClient = true;
            session.PendingContextReset = false;
            session.WelcomeSent = true;
            lock (session._historyLock)
            {
                session.MessageHistory.Clear();
                session.MessageHistory.AddRange(history);
            }
            if (session.Dragon != null)
            {
                session.Dragon.ClearContext();
                session.Dragon.RestoreContext(ConversationFromHistory(history));
                session.Dragon.UpdateProjectContext(folder, SandboxModes.OutsideFolders(project));
            }
            _logger.LogInformation("Session {SessionId} selected project {Project} ({Count} saved messages)",
                sessionId, project.Name, history.Count);

            await SendMessageAsync(webSocket, new
            {
                type = "project_selected",
                sessionId,
                projectId = project.Id,
                projectName = project.Name,
                messageCount = history.Count,
                timestamp = DateTime.UtcNow
            });
            await ReplayAsync(webSocket, sessionId, history);
        }

        /// <summary>
        /// Dragon's welcome, as the conversation's first message: on the first <c>client_ready</c>, and for an empty home
        /// conversation (TASK-149). An LLM failure is sent as an error instead.
        /// </summary>
        private async Task SendWelcomeAsync(WebSocket webSocket, DragonSession session)
        {
            var sessionId = session.SessionId;
            try
            {
                session.StreamingResponseSent = false;
                var welcomeResponse = await session.Dragon!.StartSessionAsync();
                _logger.LogInformation("[Dragon] Welcome: {Response}", welcomeResponse);

                _logger.LogDebug("[Dragon] Sending welcome (isStreamed={IsStreamed})", session.StreamingResponseSent);
                await SendTrackedMessageAsync(webSocket, session, "dragon_message", new
                {
                    type = "dragon_message",
                    sessionId,
                    message = welcomeResponse,
                    timestamp = DateTime.UtcNow,
                    isStreamed = session.StreamingResponseSent
                });
                session.WelcomeSent = true;

                // Send any pending notifications (e.g., feature branches ready for merge)
                await SendPendingNotificationsAsync(webSocket, session);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogError(ex, "Failed to start Dragon session - LLM connection error");
                await SendTrackedMessageAsync(webSocket, session, "error", new
                {
                    type = "error",
                    errorType = "llm_connection",
                    sessionId,
                    message = $"Failed to connect to LLM provider: {ex.Message}",
                    timestamp = DateTime.UtcNow
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to start Dragon session");
                await SendTrackedMessageAsync(webSocket, session, "error", new
                {
                    type = "error",
                    errorType = "startup_error",
                    sessionId,
                    message = $"Failed to initialize Dragon: {ex.Message}",
                    timestamp = DateTime.UtcNow
                });
            }
        }

        /// <summary>
        /// <c>select_home</c> (TASK-149, FEATURE-026 D12): the client opened the homepage, and the session follows the
        /// user's home conversation — Dragon with no project, for starting projects. Its saved conversation becomes the
        /// session history and Dragon's context, Dragon leaves any project folder, and the client gets <c>home_selected</c>
        /// and then that conversation replayed; an empty one starts with Dragon's welcome. A running request is waited for
        /// first, as for <c>select_project</c>.
        /// </summary>
        private async Task SelectHomeAsync(WebSocket webSocket, DragonSession session)
        {
            var sessionId = session.SessionId;
            if (!await _requestQueue.WaitForSessionIdleAsync(sessionId, s_switchWait))
                _logger.LogWarning("Session {SessionId} went home while a Dragon request was still running", sessionId);

            var history = await LoadHomeHistoryAsync(session.OwnerSub) ?? new List<SessionMessage>();
            if (history.Count > _maxMessageHistory)
                history = history.Skip(history.Count - _maxMessageHistory).ToList();

            session.Home = true;
            session.SelectedByClient = false;
            session.CurrentProjectFolder = null;
            session.PendingContextReset = false;
            session.WelcomeSent = true;
            lock (session._historyLock)
            {
                session.MessageHistory.Clear();
                session.MessageHistory.AddRange(history);
            }
            if (session.Dragon != null)
            {
                session.Dragon.ClearContext();
                session.Dragon.RestoreContext(ConversationFromHistory(history));
                session.Dragon.ResetProjectContext();
            }
            _logger.LogInformation("Session {SessionId} selected the home conversation ({Count} saved messages)", sessionId, history.Count);

            await SendMessageAsync(webSocket, new
            {
                type = "home_selected",
                sessionId,
                messageCount = history.Count,
                timestamp = DateTime.UtcNow
            });
            await ReplayAsync(webSocket, sessionId, history);
            if (history.Count == 0 && session.Dragon != null)
                await SendWelcomeAsync(webSocket, session);
        }

        /// <summary>
        /// A user's saved home conversation (TASK-149): the SQL history table when there is one, else
        /// <c>{ProjectsPath}/.home/{owner}/dragon-history.json</c>. Null when nothing is saved or it cannot be read.
        /// </summary>
        private async Task<List<SessionMessage>?> LoadHomeHistoryAsync(string ownerSub)
        {
            if (_historyRepository == null)
                return await DragonSession.LoadHistoryFromFileAsync(HomeFolder(ownerSub), _logger);
            try
            {
                var json = await _historyRepository.LoadHomeHistoryJsonAsync(ownerSub);
                return json == null ? null : JsonSerializer.Deserialize<List<SessionMessage>>(json, s_readOptions);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load the home Dragon history of {Owner}", ownerSub);
                return null;
            }
        }

        /// <summary>Where a user's home conversation is kept without the SQL store.</summary>
        private string HomeFolder(string ownerSub)
        {
            var safe = string.Concat(ownerSub.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            return Path.Combine(_projectsPath, ".home", safe);
        }

        private static string? ExtractMessageContent(Dictionary<string, object>? data)
        {
            if (data == null) return null;

            if (data.TryGetValue("content", out var content))
                return content?.ToString();
            if (data.TryGetValue("message", out var message))
                return message?.ToString();

            return null;
        }

        /// <summary>
        /// Refreshes Dragon's context when a project's external paths change.
        /// Only updates if the modified project is the current session's project.
        /// </summary>
        private void RefreshDragonContextForProject(DragonSession session, string projectIdOrName)
        {
            if (session.Dragon == null || string.IsNullOrEmpty(session.CurrentProjectFolder))
                return;

            // Check if the modified project is the current session's project
            var currentProject = FindProjectByFolder(session.CurrentProjectFolder);

            if (currentProject == null)
                return;

            // Check if this update is for the current project (by ID or name)
            var isCurrentProject = string.Equals(currentProject.Id, projectIdOrName, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(currentProject.Name, projectIdOrName, StringComparison.OrdinalIgnoreCase);

            if (!isCurrentProject)
                return;

            // Get updated external paths directly from the project entity
            var allowedPaths = SandboxModes.OutsideFolders(currentProject);
            if (allowedPaths.SequenceEqual(session.Dragon.Options.AllowedExternalPaths))
                return;

            // Update Dragon's context
            session.Dragon.UpdateProjectContext(session.CurrentProjectFolder, allowedPaths);
            _logger.LogDebug("Refreshed Dragon context for {Project}: {Count} external paths",
                currentProject.Name, allowedPaths?.Count ?? 0);
        }

        /// <summary>
        /// Delegates a task to a council member (sub-agent) with detailed latency tracking
        /// </summary>
        private async Task<string> DelegateToCouncilAsync(DragonSession session, string councilMember, string task, CancellationToken ct = default)
        {
            var delegationStart = DateTime.UtcNow;
            var memberName = char.ToUpper(councilMember[0]) + councilMember.Substring(1).ToLowerInvariant();

            _logger.LogInformation("[Dragon Council] DELEGATION START {Member} | Task: {TaskPreview}",
                memberName, task.Length > 100 ? task.Substring(0, 100) + "..." : task);

            try
            {
                // For Seeker, prepend current project context including allowed external paths
                var enhancedTask = task;
                if (councilMember.ToLowerInvariant() == "seeker" && !string.IsNullOrEmpty(session.CurrentProjectFolder))
                {
                    // Find the current project to get its allowed external paths
                    var allProjects = _projectService.GetAllProjects();
                    var currentProject = allProjects.FirstOrDefault(p =>
                        !string.IsNullOrEmpty(p.Paths.Output) &&
                        string.Equals(p.Paths.Output, session.CurrentProjectFolder, StringComparison.OrdinalIgnoreCase));

                    if (currentProject != null)
                    {
                        // Get allowed external paths directly from the project entity
                        var allowedPaths = SandboxModes.OutsideFolders(currentProject);

                        if (allowedPaths.Count > 0)
                        {
                            var pathsList = string.Join("\n  - ", allowedPaths);
                            enhancedTask = $"**Current Project Context:**\n" +
                                $"Project: {currentProject.Name}\n" +
                                $"Workspace: {session.CurrentProjectFolder}\n" +
                                $"**Allowed External Paths** (you can scan these directories):\n" +
                                $"  - {pathsList}\n\n" +
                                $"**User Request:**\n{task}";
                            _logger.LogDebug("[Dragon Council] Enhanced Seeker task with project context for {Project}", currentProject.Name);
                        }
                    }
                }

                string result;
                var agentStart = DateTime.UtcNow;

                result = councilMember.ToLowerInvariant() switch
                {
                    "sage" => await session.Sage!.ProcessTaskAsync(enhancedTask, cancellationToken: ct),
                    "seeker" => await session.Seeker!.ProcessTaskAsync(enhancedTask, cancellationToken: ct),
                    "sentinel" => await session.Sentinel!.ProcessTaskAsync(enhancedTask, cancellationToken: ct),
                    "warden" => await session.Warden!.ProcessTaskAsync(enhancedTask, cancellationToken: ct),
                    "keeper" => await session.Keeper!.ProcessTaskAsync(enhancedTask, cancellationToken: ct),
                    _ => $"Unknown council member: {councilMember}"
                };

                var agentDuration = DateTime.UtcNow - agentStart;
                var totalDuration = DateTime.UtcNow - delegationStart;

                _logger.LogInformation("[Dragon Council] DELEGATION COMPLETE {Member} | Agent: {AgentMs}ms | Total: {TotalMs}ms",
                    memberName, agentDuration.TotalMilliseconds.ToString("F0"), totalDuration.TotalMilliseconds.ToString("F0"));

                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // a cancelled run is not a council member's error
            }
            catch (Exception ex)
            {
                var totalDuration = DateTime.UtcNow - delegationStart;
                _logger.LogError(ex, "[Dragon Council] DELEGATION FAILED {Member} | Duration: {Duration}ms",
                    memberName, totalDuration.TotalMilliseconds.ToString("F0"));
                return $"Error from {councilMember}: {ex.Message}";
            }
        }

        private async Task HandleMessageAsync(WebSocket webSocket, DragonSession session, string messageText)
        {
            var sessionId = session.SessionId;

            try
            {
                var message = JsonSerializer.Deserialize<DragonMessage>(messageText, s_readOptions);
                if (message == null) return;

                var messageType = message.Type ?? message.Action;
                if (messageType?.Equals("ping", StringComparison.OrdinalIgnoreCase) == true)
                {
                    await SendMessageAsync(webSocket, new { type = "pong" });
                    return;
                }

                if (messageType == "select_project")
                {
                    await SelectProjectAsync(webSocket, session, message.ProjectId);
                    return;
                }

                if (messageType == "select_home")
                {
                    await SelectHomeAsync(webSocket, session);
                    return;
                }

                // The dock's Stop (TASK-250): only this connection's own session, so only its owner can stop it
                if (messageType == "stop_reply")
                {
                    await _requestQueue.StopSessionReplyAsync(session.SessionId);
                    return;
                }

                if (messageType == "answer_decision")
                {
                    // Off the session's loop (TASK-262): an answer can take a model call (another proposal, TASK-255), and
                    // select_project, stop_reply or a message must not wait behind it. Its reply follows when it is done.
                    _ = AnswerDecisionInBackgroundAsync(webSocket, session, message.DecisionId, message.Answer);
                    return;
                }

                // Open decisions come from the store on every ready client, so an unanswered one is never lost (FEATURE-030 D6)
                if (message.Type == "client_ready")
                    await SendOpenDecisionsAsync(webSocket, session);

                // Handle client_ready signal - send welcome message only after client is prepared
                if (message.Type == "client_ready" && !session.WelcomeSent && session.Dragon != null)
                {
                    _logger.LogInformation("[Dragon] Client ready, sending welcome message");
                    await SendWelcomeAsync(webSocket, session);
                    return;
                }

                // A later client_ready (the web dock sends one after each project_selected, TASK-160) only asks for the open
                // decisions, sent above; it is not a message to Dragon
                if (message.Type == "client_ready")
                    return;

                if (message.Type == "reload")
                {
                    // A provider named here becomes the whole server's for Dragon, so it takes what setting it takes (TASK-361)
                    if (!string.IsNullOrEmpty(message.Provider) && !session.Has(KoboldLairPermissionChecker.ManageConfig))
                    {
                        await SendMessageAsync(webSocket, new
                        {
                            type = "error",
                            errorType = "forbidden",
                            sessionId = session.SessionId,
                            message = $"Changing Dragon's provider was refused: {CouncilPermissions.Refusal(KoboldLairPermissionChecker.ManageConfig)}",
                            timestamp = DateTime.UtcNow
                        });
                        return;
                    }
                    await ReloadAgentAsync(session, message.Provider);
                    return;
                }

                if (message.Type == "clear_context")
                {
                    await ClearContextAsync(session);
                    return;
                }

                _logger.LogInformation("Dragon received: {Message}", message.Message);
                TrackMessage(session, "user_message", new Dictionary<string, object> { ["role"] = "user", ["content"] = message.Message! });

                // Validate session is properly initialized before processing
                if (session.Dragon == null)
                {
                    _logger.LogWarning("Dragon session not properly initialized (no Dragon agent), cannot process message");
                    await SendMessageAsync(webSocket, new
                    {
                        type = "error",
                        error = "session_not_ready",
                        message = "Session is not ready. Please try reconnecting.",
                        timestamp = DateTime.UtcNow
                    });
                    return;
                }

                await SendMessageAsync(webSocket, new { type = "dragon_typing", sessionId });

                // Create a request for non-blocking processing
                var requestId = Guid.NewGuid().ToString();
                var cts = new CancellationTokenSource();

                var dragonRequest = new DraCode.KoboldLair.Server.Models.Dragon.DragonRequest
                {
                    RequestId = requestId,
                    SessionId = sessionId,
                    Message = message.Message!,
                    WebSocket = webSocket,
                    CancellationTokenSource = cts,
                    QueuedAt = DateTime.UtcNow,
                    Dragon = session.Dragon
                };

                // Set up status callback to send progress updates via WebSocket
                dragonRequest.StatusCallback = async (statusType, statusMessage) =>
                {
                    if (webSocket.State == WebSocketState.Open)
                    {
                        await SendMessageAsync(webSocket, new
                        {
                            type = "dragon_status",
                            requestId,
                            sessionId,
                            statusType,
                            message = statusMessage,
                            timestamp = DateTime.UtcNow
                        });
                    }
                };

                // Dragon's reply joins the session history (and so the project's saved conversation) like the user's
                // message did. A project switch waits for this request (SelectProjectAsync), so the reply stays with
                // the project it answers.
                dragonRequest.OnStarted = () =>
                {
                    session.Ledger.Start();
                    // A path granted or revoked elsewhere (another session, the settings) holds from the next turn (TASK-364)
                    if (session.CurrentProjectFolder is { Length: > 0 } open && FindProjectByFolder(open) is { } current)
                        RefreshDragonContextForProject(session, current.Id);
                };
                // A turn that ends without Dragon's reply (stopped, timed out) still reports what its tools did (TASK-250)
                dragonRequest.BuildReceipt = () => DraCode.KoboldLair.Services.TurnReceipt.Build(session.Ledger.Entries);
                dragonRequest.OnResponse = (reply, isStreamed) =>
                {
                    // What the reply did, from the tools that ran, not from its text (TASK-234)
                    dragonRequest.Receipt = DraCode.KoboldLair.Services.TurnReceipt.Build(session.Ledger.Entries);
                    var tracked = new Dictionary<string, object>
                    {
                        ["type"] = "dragon_message",
                        ["sessionId"] = sessionId,
                        ["message"] = reply,
                        ["isStreamed"] = isStreamed,
                        ["timestamp"] = DateTime.UtcNow
                    };
                    if (reply == DragonRequestQueue.StoppedNote)
                        tracked["stopped"] = true;
                    if (DragonReceiptPayload.Receipt(dragonRequest.Receipt) is { } receipt)
                        tracked["receipt"] = receipt;
                    if (DragonReceiptPayload.Sources(dragonRequest.Receipt) is { } sources)
                        tracked["sources"] = sources;
                    TrackMessage(session, "dragon_message", tracked);
                    ApplyPendingContextReset(session);
                    return Task.CompletedTask;
                };

                // A new specification the turn wrote becomes a project, whatever became of the reply (TASK-374). The page
                // may have been reloaded meanwhile, so it is told on the session's socket of now
                dragonRequest.OnTurnEnded = async () =>
                {
                    try
                    {
                        await CheckForNewSpecifications(_sessionWebSockets.GetValueOrDefault(sessionId, webSocket), session, dragonRequest.QueuedAt);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Could not register the specification a turn wrote in session {SessionId}", sessionId);
                    }
                };

                // Enqueue for async processing (non-blocking)
                await _requestQueue.EnqueueAsync(dragonRequest);

                _logger.LogDebug("Dragon request enqueued: {RequestId}", requestId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling Dragon message");
                await SendTrackedMessageAsync(webSocket, session, "error", new
                {
                    type = "error",
                    errorType = "general",
                    sessionId,
                    message = ex.Message,
                    timestamp = DateTime.UtcNow
                });
            }
        }

        /// <summary>
        /// The most recently written <c>specification.md</c> directly under a project folder of <paramref name="projectsPath"/>
        /// that was written at or after <paramref name="sinceUtc"/>, or null. Compares UTC with UTC: a local file time
        /// against <see cref="DateTime.UtcNow"/> made every spec look new east of Greenwich (TASK-085).
        /// </summary>
        public static string? FindSpecificationWrittenSince(string projectsPath, DateTime sinceUtc, Func<string, bool>? inFolder = null)
        {
            if (!Directory.Exists(projectsPath)) return null;

            return Directory.GetDirectories(projectsPath)
                .Where(dir => inFolder == null || inFolder(dir))
                .Select(dir => Path.Combine(dir, "specification.md"))
                .Where(File.Exists)
                .Select(path => (Path: path, WrittenUtc: File.GetLastWriteTimeUtc(path)))
                .Where(s => s.WrittenUtc >= sinceUtc)
                .OrderByDescending(s => s.WrittenUtc)
                .Select(s => s.Path)
                .FirstOrDefault();
        }

        /// <summary>
        /// Whether a folder is one this session may have written a specification in: a new one it was given, or a project
        /// of the caller's; never one another person or session wrote in meanwhile (TASK-360).
        /// </summary>
        internal Func<string, bool> FoldersOf(DragonSession session)
        {
            var own = GetVisibleProjects(session).Select(p => p.Paths.Output).Concat(session.NewFolders.Keys)
                .Where(folder => !string.IsNullOrEmpty(folder)).ToList();
            return dir => own.Any(folder => SameFolder(folder, dir));
        }

        private async Task CheckForNewSpecifications(WebSocket webSocket, DragonSession session, DateTime requestStartedUtc)
        {
            var latestSpec = FindSpecificationWrittenSince(_projectsPath, requestStartedUtc, FoldersOf(session));
            if (latestSpec != null)
            {
                {
                    var projectFolder = Path.GetDirectoryName(latestSpec)!;
                    var projectName = Path.GetFileName(projectFolder);

                    // Check git status for the project
                    var gitInstalled = await _gitService.IsGitInstalledAsync();
                    var gitInitialized = gitInstalled && await _gitService.IsRepositoryAsync(projectFolder);
                    var gitStatus = gitInitialized ? "initialized" : (gitInstalled ? "not_initialized" : "not_installed");

                    // Set current project folder and load history if available — not in a workspace, which keeps the project
                    // the person opened and is offered the new one below (TASK-190)
                    var keepsSelected = session.SelectedByClient && !session.Home;
                    if (!keepsSelected && session.CurrentProjectFolder != projectFolder)
                    {
                        session.CurrentProjectFolder = projectFolder;
                        var loadedHistory = session.Home ? null : await LoadProjectHistoryAsync(projectFolder);
                        if (loadedHistory != null && loadedHistory.Count > 0)
                        {
                            // Only load if session history is empty or very different
                            lock (session._historyLock)
                            {
                                if (session.MessageHistory.Count == 0)
                                {
                                    session.MessageHistory.AddRange(loadedHistory);
                                    _logger.LogInformation("Loaded {Count} messages from history for project {Project}", loadedHistory.Count, projectName);
                                }
                            }
                        }
                    }

                    // Registered first, so the message can name the project and a homepage that reloads on it finds it (TASK-149)
                    string? projectId = null;
                    try
                    {
                        // Check if this folder already belongs to an existing project (e.g., imported project)
                        var existingProject = _projectService.GetAllProjects()
                            .FirstOrDefault(p => !string.IsNullOrEmpty(p.Paths.Output) &&
                                string.Equals(Path.GetFullPath(p.Paths.Output), Path.GetFullPath(projectFolder), StringComparison.OrdinalIgnoreCase));

                        if (existingProject != null)
                        {
                            // Link specification to existing project instead of creating a new one
                            _projectService.UpdateSpecificationPath(existingProject.Id, latestSpec);
                            projectId = existingProject.Id;
                            _logger.LogInformation("Linked specification to existing project: {Name} ({Id})", existingProject.Name, existingProject.Id);
                        }
                        else
                        {
                            // The person's answer to Sage's lifecycle question, if asked; else on (TASK-211, D5)
                            var lifecycle = await SpecificationService.ReadLifecycleChoiceAsync(projectFolder) ?? true;
                            var project = _projectService.RegisterProject(projectName, latestSpec, session.OwnerSub, lifecycle);
                            await _projectService.RefreshLifecycleLayerAsync(project); // the layer, when on (TASK-213)
                            projectId = project.Id;
                            _logger.LogInformation("Auto-registered project: {Name} ({Id}, Owner: {Owner})", projectName, project.Id, session.OwnerSub);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to auto-register project: {Path}", latestSpec);
                    }

                    await SendTrackedMessageAsync(webSocket, session, "specification_created", new
                    {
                        type = "specification_created",
                        sessionId = session.SessionId,
                        filename = "specification.md",
                        path = latestSpec,
                        projectFolder,
                        projectId,
                        timestamp = DateTime.UtcNow,
                        gitStatus,
                        gitInstalled,
                        gitInitialized
                    });

                    if (keepsSelected && projectId != null && !SameFolder(session.CurrentProjectFolder, projectFolder)
                        && _projectService.GetProject(projectId) is { } created)
                        await OfferProjectSwitchAsync(session, created);
                }
            }
        }

        /// <summary>
        /// Tells the client Dragon loaded another project from the chat while the session stays on the one the person
        /// opened (TASK-190): <c>project_switch_offered</c>, which the web dock shows as a notice to open that project.
        /// Only a project the caller can see; not saved to the conversation, as it is an offer, not a message.
        /// </summary>
        private async Task OfferProjectSwitchAsync(DragonSession session, Project project)
        {
            if (!GetVisibleProjects(session).Any(p => p.Id == project.Id))
                return;
            if (!_sessionWebSockets.TryGetValue(session.SessionId, out var webSocket))
                return;
            await SendMessageAsync(webSocket, new
            {
                type = "project_switch_offered",
                sessionId = session.SessionId,
                projectId = project.Id,
                projectName = project.Name,
                timestamp = DateTime.UtcNow
            });
        }

        private async Task SendThinkingUpdateAsync(WebSocket webSocket, DragonSession session, string sessionId, string eventType, string content, string? agentSource = null)
        {
            try
            {
                string? toolName = null;
                string? description = null;
                string? category = null; // Groups: "tool", "thinking", "delegation", "reading", "writing"

                if (eventType == "tool_call" && content.StartsWith("Tool: "))
                {
                    var lines = content.Split('\n', 2);
                    toolName = lines[0].Substring(6).Trim();
                    description = GetToolDescription(toolName, lines.Length > 1 ? lines[1] : null);
                    category = "tool";
                }
                else if (eventType == "tool_result" && content.StartsWith("Result from "))
                {
                    var colonIndex = content.IndexOf(':');
                    if (colonIndex > 12)
                    {
                        toolName = content.Substring(12, colonIndex - 12);
                        description = GetToolResultDescription(toolName, content.Substring(colonIndex + 1).TrimStart('\n'));
                        category = "tool";
                    }
                }
                else if (eventType == "info")
                {
                    if (content.StartsWith("ITERATION"))
                    {
                        // Extract iteration number for the client
                        var iterNum = content.Replace("ITERATION ", "").Replace(" (streaming)", "").Trim();
                        description = int.TryParse(iterNum, out var n) && n > 1
                            ? $"Thinking (round {n})..."
                            : "Thinking...";
                        category = "thinking";
                    }
                    else if (content.StartsWith("Stop reason:"))
                    {
                        description = null; // Don't surface internal stop reasons
                    }
                    else
                    {
                        description = content;
                        category = "thinking";
                    }
                }
                else if (eventType == "debug")
                {
                    // Surface LLM connection latency to help users understand waits
                    if (content.Contains("LLM connected in"))
                    {
                        description = "Waiting for AI response...";
                        category = "thinking";
                    }
                    else if (content.Contains("First token received"))
                    {
                        description = "AI is responding...";
                        category = "thinking";
                    }
                    else
                    {
                        return; // Don't surface other debug messages
                    }
                }
                else if (eventType == "warning")
                {
                    description = content;
                    category = "warning";
                }

                if (description == null) return;

                await SendMessageAsync(webSocket, new
                {
                    type = "dragon_thinking",
                    sessionId,
                    eventType,
                    toolName,
                    description,
                    category = category ?? "thinking",
                    agent = agentSource, // Which agent is active (Dragon, Sage, Seeker, etc.)
                    timestamp = DateTime.UtcNow
                });
            }
            catch (WebSocketException)
            {
                // Client disconnected during processing - not an error
                _logger.LogDebug("Client disconnected during thinking update send");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error sending thinking update");
            }
        }

        /// <summary>
        /// Returns a human-readable description for a tool being called.
        /// </summary>
        private static string GetToolDescription(string toolName, string? inputLine)
        {
            return toolName switch
            {
                "list_projects" => "Loading projects...",
                "delegate_to_council" => GetDelegationDescription(inputLine),
                "read_file" => GetFileOperationDescription("Reading", inputLine),
                "list_files" => GetFileOperationDescription("Browsing", inputLine),
                "manage_specification" => "Working on specification...",
                "manage_features" => "Managing features...",
                "approve_specification" => "Approving project for processing...",
                "add_existing_project" => "Importing project...",
                "git_status" => "Checking git status...",
                "git_merge" => "Merging branches...",
                "manage_external_paths" => "Configuring paths...",
                "retry_analysis" => "Retrying analysis...",
                "agent_status" => "Checking agent status...",
                "retry_failed_task" => "Retrying failed task...",
                "set_task_priority" => "Updating task priority...",
                "pause_project" => "Pausing project...",
                "resume_project" => "Resuming project...",
                "suspend_project" => "Suspending project...",
                "cancel_project" => "Cancelling project...",
                "view_specification_history" => "Loading specification history...",
                _ => $"Running {toolName}..."
            };
        }

        private static string GetDelegationDescription(string? inputLine)
        {
            if (string.IsNullOrEmpty(inputLine)) return "Consulting the Council...";

            // Try to extract council_member from Input JSON
            try
            {
                if (inputLine.StartsWith("Input: "))
                {
                    var json = inputLine.Substring(7);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("council_member", out var member))
                    {
                        return member.GetString()?.ToLowerInvariant() switch
                        {
                            "sage" => "Consulting Sage (specifications)...",
                            "seeker" => "Dispatching Seeker (scanning)...",
                            "sentinel" => "Alerting Sentinel (git)...",
                            "warden" => "Summoning Warden (the work in progress)...",
                            "keeper" => "Calling Keeper (settings)...",
                            _ => "Consulting the Council..."
                        };
                    }
                }
            }
            catch { /* Parse failed, use default */ }

            return "Consulting the Council...";
        }

        private static string GetFileOperationDescription(string verb, string? inputLine)
        {
            if (string.IsNullOrEmpty(inputLine)) return $"{verb} files...";

            try
            {
                if (inputLine.StartsWith("Input: "))
                {
                    var json = inputLine.Substring(7);
                    using var doc = JsonDocument.Parse(json);

                    // read_file has "path", list_files has "directory"
                    if (doc.RootElement.TryGetProperty("path", out var path))
                    {
                        var filename = Path.GetFileName(path.GetString() ?? "");
                        return string.IsNullOrEmpty(filename) ? $"{verb} files..." : $"{verb} {filename}...";
                    }
                    if (doc.RootElement.TryGetProperty("directory", out var dir))
                    {
                        var dirname = Path.GetFileName((dir.GetString() ?? "").TrimEnd('/', '\\'));
                        return string.IsNullOrEmpty(dirname) ? $"{verb} directory..." : $"{verb} {dirname}/...";
                    }
                }
            }
            catch { /* Parse failed, use default */ }

            return $"{verb} files...";
        }

        /// <summary>
        /// Returns a human-readable summary of a tool result.
        /// </summary>
        private static string GetToolResultDescription(string toolName, string resultPreview)
        {
            return toolName switch
            {
                "list_projects" => "Projects loaded",
                "delegate_to_council" => "Council member responded",
                "read_file" => "File read complete",
                "list_files" => "Directory listing complete",
                "manage_specification" => "Specification updated",
                "manage_features" => "Features updated",
                "approve_specification" => "Project approved",
                "git_status" => "Git status retrieved",
                "git_merge" => "Merge complete",
                "agent_status" => "Agent status retrieved",
                _ => $"{toolName} complete"
            };
        }

        private async Task SendStreamingChunkAsync(WebSocket webSocket, DragonSession session, string sessionId, string chunk)
        {
            try
            {
                await SendMessageAsync(webSocket, new
                {
                    type = "dragon_stream",
                    sessionId,
                    chunk,
                    timestamp = DateTime.UtcNow
                });
            }
            catch (WebSocketException)
            {
                // Client disconnected during streaming - not an error
                _logger.LogDebug("Client disconnected during streaming chunk send");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error sending streaming chunk");
            }
        }

        private Task<bool> SendMessageAsync(WebSocket webSocket, object data) =>
            webSocket.TrySendTextAsync(JsonSerializer.SerializeToUtf8Bytes(data, s_writeOptions), _logger);

        /// <summary>
        /// Sends any pending project notifications to the client.
        /// Called after welcome message and project switches.
        /// </summary>
        internal async Task SendPendingNotificationsAsync(WebSocket webSocket, DragonSession session)
        {
            if (_notificationService == null || string.IsNullOrEmpty(session.CurrentProjectFolder))
                return;

            try
            {
                // Get project name from active project
                var project = _projectService.GetAllProjects()
                    .FirstOrDefault(p =>
                    {
                        var folder = Path.Combine(_projectsPath, p.Name.ToLowerInvariant().Replace(" ", "-"));
                        return string.Equals(folder, session.CurrentProjectFolder, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(p.Name, Path.GetFileName(session.CurrentProjectFolder), StringComparison.OrdinalIgnoreCase);
                    });

                if (project == null || string.IsNullOrEmpty(project.Name))
                    return;
                var projectName = project.Name;

                // Decision cards are sent from the decision store on client_ready instead, and retired when answered
                var notifications = _notificationService.GetPendingNotifications(projectName)
                    .Where(n => n.Type != PendingDecisionNotification.RequiredType)
                    .ToList();
                if (notifications.Count == 0)
                    return;

                var sentIds = new List<string>();
                foreach (var notification in notifications)
                {
                    var sent = await SendTrackedMessageAsync(webSocket, session, "project_notification", new
                    {
                        type = "project_notification",
                        notificationType = notification.Type,
                        sessionId = session.SessionId,
                        message = notification.Message,
                        metadata = notification.Metadata,
                        timestamp = notification.CreatedAt
                    });
                    if (!sent)
                        break; // the connection is gone; the rest stay pending for the next one
                    sentIds.Add(notification.Id);
                }

                // Only what was sent is read: a notification that arrived meanwhile, or one not sent, stays pending
                // and only by someone it was for: a viewer looking in leaves it unread for the owner (TASK-370)
                if (MayChange(session, project))
                    _notificationService.MarkAsRead(projectName, sentIds);
                if (sentIds.Count < notifications.Count)
                    _logger.LogWarning("Sent {Sent} of {Count} pending notifications for project {Project}; the rest stay pending",
                        sentIds.Count, notifications.Count, projectName);
                else
                    _logger.LogInformation("Sent {Count} pending notifications for project {Project}", notifications.Count, projectName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error sending pending notifications");
            }
        }

        private async Task<bool> SendTrackedMessageAsync(WebSocket webSocket, DragonSession session, string messageType, object data)
        {
            var messageId = Guid.NewGuid().ToString();

            // Serialize to JSON, parse back as dictionary for uniform storage
            var json = JsonSerializer.Serialize(data, s_writeOptions);
            var dict = JsonSerializer.Deserialize<Dictionary<string, object>>(json, s_readOptions)
                       ?? new Dictionary<string, object>();
            dict["messageId"] = messageId;

            TrackMessage(session, messageType, dict, messageId);

            // Re-serialize with messageId included
            return await webSocket.TrySendTextAsync(JsonSerializer.SerializeToUtf8Bytes(dict, s_writeOptions), _logger);
        }

        private void TrackMessage(DragonSession session, string messageType, Dictionary<string, object> data, string? messageId = null)
        {
            messageId ??= Guid.NewGuid().ToString();
            
            lock (session._historyLock)
            {
                session.MessageHistory.Add(new SessionMessage(messageId, messageType, data, DateTime.UtcNow));
                session.LastMessageId = messageId;

                // Efficient trimming: remove excess items in one operation instead of O(n²) loop
                var excess = session.MessageHistory.Count - _maxMessageHistory;
                if (excess > 0)
                    session.MessageHistory.RemoveRange(0, excess);
            }

            // Persist history — prefer SQL (serialized, no race) with file as fallback. The home conversation is the owner's,
            // wherever the folder points (TASK-149)
            if (session.Home)
            {
                List<SessionMessage> snapshot;
                lock (session._historyLock)
                {
                    snapshot = new List<SessionMessage>(session.MessageHistory);
                }
                if (_historyRepository != null)
                    _ = _historyRepository.SaveHomeHistoryAsync(session.OwnerSub, snapshot);
                else
                    _ = Task.Run(() => session.SaveHistoryToFileAsync(HomeFolder(session.OwnerSub), _logger));
            }
            else if (!string.IsNullOrEmpty(session.CurrentProjectFolder)
                && (FindProjectByFolder(session.CurrentProjectFolder) is not { } project || MayChange(session, project)))
            {
                if (_historyRepository != null)
                {
                    // SQL write is serialized via semaphore — safe for concurrent messages
                    List<SessionMessage> snapshot;
                    lock (session._historyLock)
                    {
                        snapshot = new List<SessionMessage>(session.MessageHistory);
                    }
                    _ = _historyRepository.SaveHistoryAsync(session.CurrentProjectFolder, snapshot);
                }
                else
                {
                    // Fallback: fire-and-forget file save (legacy, has race condition)
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await session.SaveHistoryToFileAsync(session.CurrentProjectFolder, _logger);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Failed to persist Dragon history for session {SessionId}", session.SessionId);
                        }
                    });
                }
            }
        }

        private async Task ReloadAgentAsync(DragonSession session, string? providerOverride = null)
        {
            var sessionId = session.SessionId;
            if (!_sessionWebSockets.TryGetValue(sessionId, out var webSocket)) return;

            try
            {
                if (!string.IsNullOrEmpty(providerOverride))
                    _providerConfigService.SetProviderForAgent("dragon", providerOverride);

                CreateSessionAgents(session);
                
                lock (session._historyLock)
                {
                    session.MessageHistory.Clear();
                }

                // Set message callback for Dragon (handles final response)
                Action<string, string> dragonCallback = (type, content) =>
                {
                    if (type == "tool_call" || type == "tool_result" || type == "info" || type == "debug" || type == "warning")
                        _ = SendThinkingUpdateAsync(webSocket, session, sessionId, type, content, agentSource: "Dragon");
                    else if (type == "assistant_stream")
                        _ = SendStreamingChunkAsync(webSocket, session, sessionId, content);
                    else if (type == "assistant_final")
                    {
                        // Mark that streaming occurred - final message sent by awaited path below
                        session.StreamingResponseSent = true;
                    }
                };

                // Create named callbacks for each council member
                Action<string, string> MakeReloadCouncilCallback(string memberName) => (type, content) =>
                {
                    if (type == "tool_call" || type == "tool_result" || type == "info" || type == "debug" || type == "warning")
                        _ = SendThinkingUpdateAsync(webSocket, session, sessionId, type, content, agentSource: memberName);
                    else if (type == "assistant_final")
                        // Forward council member final responses so client knows they're done
                        _ = SendThinkingUpdateAsync(webSocket, session, sessionId, type, content, agentSource: memberName);
                };

                session.Dragon!.SetMessageCallback(dragonCallback);
                session.Sage!.SetMessageCallback(MakeReloadCouncilCallback("Sage"));
                session.Seeker!.SetMessageCallback(MakeReloadCouncilCallback("Seeker"));
                session.Sentinel!.SetMessageCallback(MakeReloadCouncilCallback("Sentinel"));
                session.Warden!.SetMessageCallback(MakeReloadCouncilCallback("Warden"));
                session.Keeper!.SetMessageCallback(MakeReloadCouncilCallback("Keeper"));

                // Reset streaming flag before processing
                session.StreamingResponseSent = false;
                var welcomeResponse = await session.Dragon.StartSessionAsync();

                // Always send through the reliable awaited path
                _logger.LogDebug("[Dragon] Sending reload welcome (isStreamed={IsStreamed})", session.StreamingResponseSent);
                await SendTrackedMessageAsync(webSocket, session, "dragon_reloaded", new
                {
                    type = "dragon_reloaded",
                    sessionId,
                    message = $"Dragon Council reloaded.\n\n{welcomeResponse}",
                    timestamp = DateTime.UtcNow,
                    isStreamed = session.StreamingResponseSent
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error reloading Dragon");
                await SendTrackedMessageAsync(webSocket, session, "error", new
                {
                    type = "error",
                    sessionId,
                    message = $"Failed to reload: {ex.Message}",
                    timestamp = DateTime.UtcNow
                });
            }
        }

        private async Task ClearContextAsync(DragonSession session)
        {
            var sessionId = session.SessionId;
            if (!_sessionWebSockets.TryGetValue(sessionId, out var webSocket)) return;

            session.Dragon?.ClearContext();
            
            lock (session._historyLock)
            {
                session.MessageHistory.Clear();
            }

            await SendTrackedMessageAsync(webSocket, session, "context_cleared", new
            {
                type = "context_cleared",
                sessionId,
                message = "Conversation context cleared.",
                timestamp = DateTime.UtcNow
            });
        }

        /// <summary>
        /// The projects visible to a Dragon session — scoped to the session owner unless the
        /// caller is an admin (`view_all`/`*`) or the local-dev loopback principal (FEATURE-019 D10).
        /// This is the per-caller scoping seam for the live Dragon surface; TASK-043 reuses the same
        /// repository methods for the REST API.
        /// </summary>
        private List<Project> GetVisibleProjects(DragonSession session)
        {
            return session.IsAdmin
                ? _projectService.GetAllProjects()
                : _projectRepository.GetAllForOwner(session.OwnerSub);
        }

        private List<DecisionDesk.ProjectRef> VisibleProjectRefs(DragonSession session) =>
            GetVisibleProjects(session).Select(p => new DecisionDesk.ProjectRef(p.Id, p.Name)).ToList();

        /// <summary>
        /// Every open decision of the session's projects as a <c>decision_required</c> card, the shape a live one has
        /// (TASK-024). Not kept in the session history: the store, read on the next connect, is what is current.
        /// </summary>
        private async Task SendOpenDecisionsAsync(WebSocket webSocket, DragonSession session)
        {
            if (_decisionDesk == null)
                return;
            try
            {
                foreach (var (project, decision) in await _decisionDesk.OpenAsync(VisibleProjectRefs(session)))
                {
                    await SendMessageAsync(webSocket, new
                    {
                        type = "project_notification",
                        notificationType = PendingDecisionNotification.RequiredType,
                        sessionId = session.SessionId,
                        projectName = project.Name,
                        message = PendingDecisionNotification.QuestionText(decision),
                        metadata = PendingDecisionNotification.ToMetadata(decision),
                        timestamp = decision.CreatedAt
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not send the open decisions of session {SessionId}", session.SessionId);
            }
        }

        /// <summary>A person's answer to a decision card (TASK-024); the reply says what became of it.</summary>
        private async Task AnswerDecisionInBackgroundAsync(WebSocket webSocket, DragonSession session, string? decisionId, string? answer)
        {
            try
            {
                await AnswerDecisionAsync(webSocket, session, decisionId, answer);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Answering decision {DecisionId} failed", decisionId);
                await SendMessageAsync(webSocket, new
                {
                    type = "decision_answer_result",
                    sessionId = session.SessionId,
                    decisionId = decisionId ?? "",
                    result = "Failed",
                    message = "The answer could not be applied; try again.",
                    timestamp = DateTime.UtcNow
                });
            }
        }

        private async Task AnswerDecisionAsync(WebSocket webSocket, DragonSession session, string? decisionId, string? answer)
        {
            // An answer sets agents to work again, as a retry does (TASK-361); "Failed" keeps the card, with the reason
            if (!session.Has(KoboldLairPermissionChecker.ExecuteAgents))
            {
                await SendMessageAsync(webSocket, new
                {
                    type = "decision_answer_result",
                    sessionId = session.SessionId,
                    decisionId = decisionId ?? "",
                    result = "Failed",
                    message = $"The answer was not taken: {CouncilPermissions.Refusal(KoboldLairPermissionChecker.ExecuteAgents)}",
                    timestamp = DateTime.UtcNow
                });
                return;
            }

            DecisionDesk.Reply reply;
            if (_decisionDesk == null)
                reply = new DecisionDesk.Reply(decisionId ?? "", DecisionAnswerResult.NotFound, "Decisions are not kept on this server.");
            else if (string.IsNullOrWhiteSpace(decisionId) || string.IsNullOrWhiteSpace(answer))
                reply = new DecisionDesk.Reply(decisionId ?? "", DecisionAnswerResult.InvalidAnswer, "Give both decisionId and answer.");
            else
                reply = await _decisionDesk.AnswerAsync(VisibleProjectRefs(session), decisionId, answer);

            await SendMessageAsync(webSocket, new
            {
                type = "decision_answer_result",
                sessionId = session.SessionId,
                decisionId = reply.DecisionId,
                result = reply.Result.ToString(),
                message = reply.Message,
                timestamp = DateTime.UtcNow
            });
        }

        /// <summary>
        /// Upserts the user record for a session owner (FEATURE-019 D3). Best-effort: a failure is
        /// logged but never blocks the session, since ownership is keyed on the `sub` regardless.
        /// </summary>
        private async Task UpsertSessionUserAsync(string sub, string? displayName, string? email)
        {
            if (_userRepository == null || string.IsNullOrWhiteSpace(sub))
                return;

            try
            {
                await _userRepository.UpsertAsync(new DraCode.KoboldLair.Models.Users.User
                {
                    Sub = sub,
                    DisplayName = displayName,
                    Email = email
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to upsert user record for {Sub}", sub);
            }
        }

        private async Task<List<ProjectInfo>> GetProjectInfoListAsync(DragonSession session)
        {
            var projects = GetVisibleProjects(session);
            var result = new List<ProjectInfo>();
            foreach (var p in projects)
            {
                var hasGit = !string.IsNullOrEmpty(p.Paths.Output) &&
                    await _gitService.IsRepositoryAsync(p.Paths.Output);
                result.Add(new ProjectInfo
                {
                    Id = p.Id,
                    Name = p.Name,
                    OwnerId = p.OwnerId,
                    Status = p.Status.ToString(),
                    ExecutionState = p.ExecutionState.ToString(),
                    FeatureCount = GetFeatureCountForProject(p),
                    PendingFeatureCount = GetPendingFeatureCountForProject(p),
                    CreatedAt = p.Timestamps.CreatedAt,
                    UpdatedAt = p.Timestamps.UpdatedAt,
                    HasGitRepository = hasGit,
                    AllowedExternalPaths = p.Security.AllowedExternalPaths.ToList()
                });
            }
            return result;
        }

        /// <summary>
        /// Gets the feature count for a project by loading from specification.features.json
        /// </summary>
        private int GetFeatureCountForProject(Project project)
        {
            if (string.IsNullOrEmpty(project.Paths.Output))
                return 0;

            try
            {
                var featuresPath = Path.Combine(project.Paths.Output, "specification.features.json");
                if (!File.Exists(featuresPath))
                    return 0;

                var json = File.ReadAllText(featuresPath);
                var features = System.Text.Json.JsonSerializer.Deserialize<List<object>>(json);
                return features?.Count ?? 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Gets the count of pending features (status: Draft or legacy New) for a project.
        /// These are features that have been added but not yet marked Ready for Wyvern processing.
        /// </summary>
        private int GetPendingFeatureCountForProject(Project project)
        {
            if (string.IsNullOrEmpty(project.Paths.Output))
                return 0;

            try
            {
                var featuresPath = Path.Combine(project.Paths.Output, "specification.features.json");
                if (!File.Exists(featuresPath))
                    return 0;

                var json = File.ReadAllText(featuresPath);
                using var doc = System.Text.Json.JsonDocument.Parse(json);

                // Handle both wrapped format (with "features" property) and legacy format (direct array)
                var featuresElement = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && doc.RootElement.TryGetProperty("features", out var featsProp)
                    ? featsProp
                    : doc.RootElement;

                if (featuresElement.ValueKind != System.Text.Json.JsonValueKind.Array)
                    return 0;

                int pendingCount = 0;
                foreach (var feature in featuresElement.EnumerateArray())
                {
                    if (feature.TryGetProperty("Status", out var statusProp) &&
                        statusProp.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var status = statusProp.GetString();
                        // Count Draft and legacy New as pending
                        if (status == "Draft" || status == "New")
                        {
                            pendingCount++;
                        }
                    }
                }

                return pendingCount;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Gets project status and error message for retry tool
        /// </summary>
        private (bool Success, string? ErrorMessage, string? Status) GetProjectStatusForRetry(CallerProjects projects, string projectIdOrName)
        {
            var project = projects.Find(projectIdOrName);

            if (project == null)
            {
                return (false, null, null);
            }

            return (true, project.Tracking.ErrorMessage, project.Status.ToString());
        }

        /// <summary>
        /// Gets list of failed projects for retry tool
        /// </summary>
        private List<(string Id, string Name, string Status, string? ErrorMessage)> GetFailedProjects(CallerProjects projects)
        {
            return projects.All
                .Where(p => p.Status == ProjectStatus.Failed)
                .Select(p => (p.Id, p.Name, p.Status.ToString(), p.Tracking.ErrorMessage))
                .ToList();
        }

        /// <summary>What runs in the caller's projects, for Warden's agent_status tool (TASK-046: built by <see cref="AgentStatusService"/>).</summary>
        private List<RunningAgentInfo> GetRunningAgents(CallerProjects projects) =>
            new AgentStatusService(_koboldFactory, _drakeFactory).Running(projects.All);

        /// <summary>The Kobolds counted: every one for an admin, else those of the caller's projects.</summary>
        private KoboldStatistics GetKoboldStats(CallerProjects projects)
        {
            var own = projects.All.Select(p => p.Id).ToHashSet();
            return _koboldFactory?.GetStatistics(k => projects.SeesEverything || (k.ProjectId != null && own.Contains(k.ProjectId)))
                ?? new KoboldStatistics();
        }

        /// <summary>What runs in one project, found by name or id.</summary>
        private RunningAgentInfo? GetRunningAgentsForProject(CallerProjects projects, string projectIdOrName)
        {
            var project = projects.Find(projectIdOrName);
            return project == null ? null : new AgentStatusService(_koboldFactory, _drakeFactory).For(project);
        }

        /// <summary>
        /// Gets projects needing verification (AwaitingVerification or Failed verification)
        /// </summary>
        private List<(string Id, string Name, string Status, string? VerificationStatus)> GetProjectsNeedingVerification(CallerProjects projects)
        {
            return projects.All
                .Where(p => p.Status == ProjectStatus.AwaitingVerification || p.VerificationStatus == VerificationStatus.Failed)
                .Select(p => (Id: p.Id, Name: p.Name, Status: p.Status.ToString(), VerificationStatus: (string?)p.VerificationStatus.ToString()))
                .ToList();
        }

        /// <summary>
        /// Resets verification state to trigger re-verification
        /// </summary>
        private bool RetryVerification(CallerProjects projects, string projectIdOrName)
        {
            var project = projects.Find(projectIdOrName);

            if (project == null || project.Status != ProjectStatus.AwaitingVerification)
                return false;

            project.VerificationStatus = VerificationStatus.NotStarted;
            project.VerificationStartedAt = null;
            project.VerificationCompletedAt = null;
            project.VerificationReport = null;
            project.VerificationChecks.Clear();
            _projectService.UpdateProject(project);
            _logger.LogInformation("Verification reset for project: {Project}", projectIdOrName);
            return true;
        }

        /// <summary>
        /// Gets verification status summary for a project
        /// </summary>
        private (bool Success, string? VerificationStatus, DateTime? LastVerified, string? Summary) GetVerificationStatus(CallerProjects projects, string projectIdOrName)
        {
            var project = projects.Find(projectIdOrName);

            if (project == null)
                return (false, null, null, null);

            var summary = project.VerificationReport != null && project.VerificationReport.Length > 500 
                ? project.VerificationReport.Substring(0, 500) + "..." 
                : project.VerificationReport;

            return (true, project.VerificationStatus.ToString(), project.VerificationCompletedAt, summary);
        }

        /// <summary>
        /// Gets full verification report for a project
        /// </summary>
        private (bool Success, string? Report) GetVerificationReport(CallerProjects projects, string projectIdOrName)
        {
            var project = projects.Find(projectIdOrName);

            if (project == null)
                return (false, null);

            return (true, project.VerificationReport);
        }

        /// <summary>
        /// Skips verification and marks project as Verified
        /// </summary>
        private bool SkipVerification(CallerProjects projects, string projectIdOrName)
        {
            var project = projects.Find(projectIdOrName);

            if (project == null || project.Status != ProjectStatus.AwaitingVerification)
                return false;

            project.VerificationStatus = VerificationStatus.Skipped;
            project.VerificationCompletedAt = DateTime.UtcNow;
            project.VerificationReport = "Verification skipped by user.";
            _projectService.UpdateProjectStatus(project.Id, ProjectStatus.Completed);
            _logger.LogInformation("Verification skipped for project: {Project} - marked as Completed", projectIdOrName);
            return true;
        }
    }
}
