using Birko.AI.Resilience.Services;
using Birko.Communication.WebSocket.Messaging;
using DraCode.KoboldLair.Factories;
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

            var stats = new StatsCommandHandler(projectService, dragonService, drakeFactory, wyvernFactory);
            var providers = new ProviderCommandHandler(providerConfigService);
            var projectConfig = new ProjectConfigCommandHandler(projectService, providerConfigService, projectRepository);
            // The queue Dragon's requests are actually in: cancel_dragon_request used to look in a second one, always empty
            var operations = new OperationsCommandHandler(logger, projectService, dragonService.RequestQueue, dragonService.MayControlSession);
            var metrics = new MetricsCommandHandler(projectService, costTracker, rateLimiter, drakeFactory, planService);

            _router = new WebSocketCommandRouter(new WebSocketCommandRouterOptions { CommandField = "command" }, logger);

            // Stats & hierarchy
            Map("get_hierarchy", async _ => await stats.GetHierarchyAsync());
            Map("get_projects", async _ => await stats.GetProjectsAsync());
            Map("get_project_agents", async d => await stats.GetProjectAgentsAsync(d));
            Map("get_stats", async _ => await stats.GetStatsAsync());

            // Provider configuration
            Map("get_providers", async _ => await providers.GetProvidersAsync());
            Map("configure_provider", async d => await providers.ConfigureProviderAsync(d));
            Map("validate_provider", async d => await providers.ValidateProviderAsync(d));
            Map("get_providers_for_agent", async d => await providers.GetProvidersForAgentAsync(d));

            // Project configuration
            Map("get_project_config", async d => await projectConfig.GetProjectConfigAsync(d));
            Map("update_project_config", async d => await projectConfig.UpdateProjectConfigAsync(d));
            Map("get_project_providers", async d => await projectConfig.GetProjectProvidersAsync(d));
            Map("update_project_providers", async d => await projectConfig.UpdateProjectProvidersAsync(d));
            Map("toggle_agent", async d => await projectConfig.ToggleAgentAsync(d));
            Map("get_agent_status", async d => await projectConfig.GetAgentStatusAsync(d));
            Map("get_all_project_configs", async _ => await projectConfig.GetAllProjectConfigsAsync());
            Map("get_project_config_full", async d => await projectConfig.GetProjectConfigFullAsync(d));
            Map("update_project_config_full", async d => await projectConfig.UpdateProjectConfigFullAsync(d));
            Map("delete_project_config", async d => await projectConfig.DeleteProjectConfigAsync(d));
            Map("get_agent_config", async d => await projectConfig.GetAgentConfigAsync(d));
            Map("update_agent_config", async d => await projectConfig.UpdateAgentConfigAsync(d));

            // Operations
            Map("retry_analysis", async d => await operations.RetryAnalysisAsync(d));
            Map("cancel_dragon_request", async d => await operations.CancelDragonRequestAsync(d, s_caller.Value));
            Map("get_implementation_summary", async d => await operations.GetImplementationSummaryAsync(d));

            // Metrics & cost tracking
            Map("get_metrics", async d => await metrics.GetMetricsAsync(d));
            Map("get_comparison", async d => await metrics.GetComparisonAsync(d));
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
        /// Maps a command. An exception other than <see cref="WebSocketCommandException"/> is unexpected: it is logged with
        /// an error reference, and the client is told only that reference, so it can be found in the log without the
        /// exception's text (paths, SQL) reaching the client.
        /// </summary>
        private void Map(string command, Func<JsonElement?, Task<object?>> handler) =>
            _router.Map(command, async (context, _) =>
            {
                // A JSON "data": null is no data, as the handlers expect
                var data = context.Data is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } d ? d : (JsonElement?)null;
                try
                {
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
