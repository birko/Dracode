namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// Base class for background services that run a task on a periodic interval,
    /// skipping cycles if the previous one is still running.
    /// </summary>
    public abstract class PeriodicBackgroundService : BackgroundService
    {
        private readonly TimeSpan _interval;
        private readonly TimeSpan _initialDelay;
        private int _isRunning;

        protected abstract ILogger Logger { get; }

        private ProjectWork? _projectWork;

        /// <summary>
        /// Each project's work this service started and is still going (TASK-290, TASK-322): a cycle starts it and does not
        /// wait for it, so no project's work holds up another's, and <see cref="StopAsync"/> waits for it.
        /// </summary>
        protected ProjectWork ProjectWork => LazyInitializer.EnsureInitialized(ref _projectWork, () => new ProjectWork(Logger));

        /// <summary>Completes when every project's work started so far has ended.</summary>
        internal Task WhenIdleAsync() => ProjectWork.WhenIdleAsync();

        /// <summary>
        /// Stops the cycles, then waits for every project's work: it was given the stopping token, so a Kobold's run saves
        /// its plan and ends, and an analysis or a verification ends, before the host goes on to flush the task files
        /// (TASK-121, TASK-290, TASK-322).
        /// </summary>
        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            try
            {
                await WhenIdleAsync().WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Logger.LogWarning("{Service}: the shutdown budget ran out while project work was still ending", GetType().Name);
            }
        }

        protected PeriodicBackgroundService(TimeSpan interval, TimeSpan? initialDelay = null)
        {
            _interval = interval;
            _initialDelay = initialDelay ?? TimeSpan.Zero;
        }

        /// <summary>
        /// The work to perform each cycle. Called only if the previous cycle has completed.
        /// </summary>
        protected abstract Task ExecuteCycleAsync(CancellationToken stoppingToken);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Logger.LogInformation("{Service} started. Interval: {Interval}s",
                GetType().Name, _interval.TotalSeconds);

            if (_initialDelay > TimeSpan.Zero)
                await Task.Delay(_initialDelay, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(_interval, stoppingToken);

                if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                {
                    Logger.LogDebug("{Service} previous cycle still running, skipping", GetType().Name);
                    continue;
                }

                try
                {
                    await ExecuteCycleAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Error in {Service} cycle", GetType().Name);
                }
                finally
                {
                    Interlocked.Exchange(ref _isRunning, 0);
                }
            }

            Logger.LogInformation("{Service} stopped", GetType().Name);
        }
    }
}
