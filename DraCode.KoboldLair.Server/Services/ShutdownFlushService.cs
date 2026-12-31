using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// Saves what is still in memory when the server stops (TASK-121): Drakes' pending task-file saves, the plans waiting to be written (TASK-388), the shared
    /// planning contexts, pending notifications and the run records not yet stored (TASK-185). It is registered before the background services, and hosted
    /// services stop in reverse order, so it runs after <see cref="DrakeExecutionService"/> has drained its runs — the
    /// host cancels that service's stopping token, the runs save their plans and end, and its cycle returns. Everything
    /// is bounded by <c>HostOptions.ShutdownTimeout</c>; nothing waits on a fixed sleep.
    /// </summary>
    public class ShutdownFlushService : IHostedService
    {
        private readonly DrakeFactory _drakeFactory;
        private readonly KoboldPlanService _plans;
        private readonly SharedPlanningContextService _planningContext;
        private readonly ProjectNotificationService _notifications;
        private readonly RunRegistry _runs;
        private readonly Birko.AI.Resilience.Services.ProviderCircuitBreaker? _circuitBreaker;
        private readonly ILogger<ShutdownFlushService> _logger;

        // Taken when the host starts: by the time hosted services stop, a test host has already disposed its provider
        public ShutdownFlushService(DrakeFactory drakeFactory, KoboldPlanService plans, SharedPlanningContextService planningContext,
            ProjectNotificationService notifications, RunRegistry runs, ILogger<ShutdownFlushService> logger,
            Birko.AI.Resilience.Services.ProviderCircuitBreaker? circuitBreaker = null)
        {
            _circuitBreaker = circuitBreaker;
            _runs = runs;
            _drakeFactory = drakeFactory;
            _plans = plans;
            _planningContext = planningContext;
            _notifications = notifications;
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                var drakes = _drakeFactory.GetAllDrakes();
                if (drakes.Count > 0)
                {
                    _logger.LogInformation("Flushing {Count} Drake save channel(s)...", drakes.Count);
                    await Task.WhenAll(drakes.Select(d => d.FlushAndCloseAsync())).WaitAsync(cancellationToken);
                }

                await _plans.FlushAllAsync(cancellationToken).WaitAsync(cancellationToken);

                _logger.LogInformation("Persisting shared planning contexts on shutdown...");
                await _planningContext.PersistAllContextsAsync().WaitAsync(cancellationToken);

                _logger.LogInformation("Persisting pending notifications on shutdown...");
                _notifications.PersistAll();

                _logger.LogInformation("Storing run records on shutdown...");
                await _runs.FlushAsync().WaitAsync(cancellationToken);

                // The breaker writes each change in the background (TASK-128): the last ones land before the process ends
                if (_circuitBreaker != null)
                    await _circuitBreaker.FlushPersistenceAsync().WaitAsync(cancellationToken);

                _logger.LogInformation("Graceful shutdown complete");
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Shutdown timeout reached before everything was saved");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during graceful shutdown");
            }
        }
    }
}
