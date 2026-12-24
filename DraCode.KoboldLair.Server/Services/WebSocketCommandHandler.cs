using Birko.AI.Resilience.Services;
using Birko.Communication.AspNetCore;
using Birko.Communication.WebSocket.Messaging;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Server.Auth;
using DraCode.KoboldLair.Server.Services.CommandHandlers;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Services;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// The /wyvern commands (TASK-137), on Birko's <see cref="WebSocketCommandRouter"/>: the web client's ApiClient sends
    /// <c>{ type: "command", id, command, data }</c>, and every reply, an error included, carries the request's id. A
    /// handler's expected error (<see cref="WebSocketCommandException"/>) reaches the client as written; an unexpected one
    /// reaches it only as an error reference, which the server log carries with the full exception.
    /// </summary>
    public class WebSocketCommandHandler
    {
        private readonly ILogger<WebSocketCommandHandler> _logger;
        private readonly WebSocketCommandRouter _router;
        private readonly IProjectRepository _projects;

        public WebSocketCommandHandler(
            ILogger<WebSocketCommandHandler> logger,
            ProjectService projectService,
            DragonService dragonService,
            ProviderConfigurationService providerConfigService,
            IProjectRepository projectRepository,
            DrakeFactory drakeFactory,
            WyvernFactory wyvernFactory,
            CostTrackingService? costTracker = null,
            ProviderRateLimiter? rateLimiter = null,
            KoboldPlanService? planService = null)
        {
            _logger = logger;
            _projects = projectRepository;

            var stats = new StatsCommandHandler(projectService, dragonService, drakeFactory, wyvernFactory);
            var providers = new ProviderCommandHandler(providerConfigService);
            var projectConfig = new ProjectConfigCommandHandler(projectService, providerConfigService, projectRepository);
            // The queue Dragon's requests are actually in: cancel_dragon_request used to look in a second one, always empty
            var operations = new OperationsCommandHandler(logger, projectService, dragonService.RequestQueue, dragonService.MayControlSession);
            var metrics = new MetricsCommandHandler(projectService, costTracker, rateLimiter, drakeFactory, planService);

            _router = new WebSocketCommandRouter(new WebSocketCommandRouterOptions { CommandField = "command" }, logger);

            // Stats & hierarchy
            Map("get_hierarchy", ServerWide, async _ => await stats.GetHierarchyAsync());
            Map("get_projects", Scoped, async _ => await stats.GetProjectsAsync(p => Sees(s_caller.Value, p)));
            Map("get_project_agents", OnProject(), async d => await stats.GetProjectAgentsAsync(d));
            Map("get_stats", ServerWide, async _ => await stats.GetStatsAsync());

            // Provider configuration
            Map("get_providers", Anyone, async _ => await providers.GetProvidersAsync());
            Map("configure_provider", Needs(KoboldLairPermissionChecker.ManageConfig), async d => await providers.ConfigureProviderAsync(d));
            Map("validate_provider", Anyone, async d => await providers.ValidateProviderAsync(d));
            Map("get_providers_for_agent", Anyone, async d => await providers.GetProvidersForAgentAsync(d));

            // Project configuration
            Map("get_project_config", OnProject(), async d => await projectConfig.GetProjectConfigAsync(d));
            Map("update_project_config", OnProject(KoboldLairPermissionChecker.ManageProjects), async d => await projectConfig.UpdateProjectConfigAsync(d));
            Map("get_project_providers", OnProject(), async d => await projectConfig.GetProjectProvidersAsync(d));
            Map("update_project_providers", OnProject(KoboldLairPermissionChecker.ManageProjects), async d => await projectConfig.UpdateProjectProvidersAsync(d));
            Map("toggle_agent", OnProject(KoboldLairPermissionChecker.ManageProjects), async d => await projectConfig.ToggleAgentAsync(d));
            Map("get_agent_status", OnProject(), async d => await projectConfig.GetAgentStatusAsync(d));
            Map("get_all_project_configs", Scoped, async _ => await projectConfig.GetAllProjectConfigsAsync(p => Sees(s_caller.Value, p)));
            Map("get_project_config_full", OnProject(), async d => await projectConfig.GetProjectConfigFullAsync(d));
            Map("update_project_config_full", OnProject(KoboldLairPermissionChecker.ManageProjects), async d => await projectConfig.UpdateProjectConfigFullAsync(d));
            Map("delete_project_config", OnProject(KoboldLairPermissionChecker.ManageProjects), async d => await projectConfig.DeleteProjectConfigAsync(d));
            Map("get_agent_config", OnProject(), async d => await projectConfig.GetAgentConfigAsync(d));
            Map("update_agent_config", OnProject(KoboldLairPermissionChecker.ManageProjects), async d => await projectConfig.UpdateAgentConfigAsync(d));

            // Operations
            Map("retry_analysis", OnProject(KoboldLairPermissionChecker.ExecuteAgents), async d => await operations.RetryAnalysisAsync(d));
            Map("cancel_dragon_request", Scoped, async d => await operations.CancelDragonRequestAsync(d, s_caller.Value));
            Map("get_implementation_summary", OnProject(), async d => await operations.GetImplementationSummaryAsync(d));

            // Metrics & cost tracking
            Map("get_metrics", ServerWide, async d => await metrics.GetMetricsAsync(d));
            Map("get_comparison", OnProject(), async d => await metrics.GetComparisonAsync(d));
        }

        /// <summary>Who sent the command being handled (TASK-250), for the commands that act on a person's own things.</summary>
        private static readonly AsyncLocal<KoboldCaller?> s_caller = new();

        /// <summary>Handles one command message from <paramref name="caller"/> and sends its reply on <paramref name="webSocket"/>.</summary>
        public async Task HandleCommandAsync(WebSocket webSocket, string messageText, KoboldCaller? caller = null)
        {
            s_caller.Value = caller;
            try
            {
                await _router.HandleAsync(webSocket, messageText);
            }
            finally
            {
                s_caller.Value = null;
            }
        }

        /// <summary>
        /// Who may use a command (TASK-344), checked before its handler runs. Every command names one, so none is added
        /// without. The caller of a server without sign-in holds every permission; no caller at all holds none.
        /// </summary>
        private delegate void AccessRule(KoboldCaller? caller, JsonElement? data);

        /// <summary>Any signed-in caller: nothing of a project or a person is in the answer.</summary>
        private static readonly AccessRule Anyone = (_, _) => { };

        /// <summary>Any signed-in caller; the handler answers only with what is theirs.</summary>
        private static readonly AccessRule Scoped = (_, _) => { };

        /// <summary>Figures over every project and person.</summary>
        private static readonly AccessRule ServerWide = Needs(KoboldLairPermissionChecker.ViewAll);

        private static AccessRule Needs(string permission) => (caller, _) => Require(caller, permission);

        /// <summary>
        /// A command on the project its <c>projectId</c> names: one the caller sees, answered as not found otherwise, as
        /// <c>/api/v1</c> does, and then <paramref name="permission"/> when it changes something.
        /// </summary>
        private AccessRule OnProject(string? permission = null) => (caller, data) =>
        {
            if (data == null)
                throw new WebSocketCommandException("This command needs data.");
            var projectId = data.Value.TryGetProperty("projectId", out var id) ? id.GetString() : null;
            if (string.IsNullOrEmpty(projectId))
                throw new WebSocketCommandException("projectId is required");
            if (_projects.GetById(projectId) is not { } project || !Sees(caller, project))
                throw new WebSocketCommandException($"Project not found: {projectId}");
            if (permission != null)
                Require(caller, permission);
        };

        private static void Require(KoboldCaller? caller, string permission)
        {
            if (caller?.Has(permission) != true)
                throw new WebSocketCommandException($"This command needs the '{permission}' permission.");
        }

        private static bool Sees(KoboldCaller? caller, Project project) =>
            caller != null && OwnerAccess.CanAccess(caller.Sub, project.OwnerId, caller.IsAdmin);

        /// <summary>
        /// Maps a command under its <paramref name="access"/> rule.
        /// An exception other than <see cref="WebSocketCommandException"/> is unexpected: it is logged with an error reference, and the client is told only that reference, so it can be found in the log without the
        /// exception's text (paths, SQL) reaching the client.
        /// </summary>
        private void Map(string command, AccessRule access, Func<JsonElement?, Task<object?>> handler) =>
            _router.Map(command, async (context, _) =>
            {
                // A JSON "data": null is no data, as the handlers expect
                var data = context.Data is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } d ? d : (JsonElement?)null;
                try
                {
                    access(s_caller.Value, data);
                    return await handler(data);
                }
                catch (WebSocketCommandException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var reference = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
                    _logger.LogError(ex, "Command {Command} failed unexpectedly (error ref {Reference})", command, reference);
                    throw new WebSocketCommandException(
                        $"Command '{command}' failed unexpectedly (error ref {reference}); the server log has the details.", ex);
                }
            });
    }
}
