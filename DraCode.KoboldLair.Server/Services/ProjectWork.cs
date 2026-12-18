using System.Collections.Concurrent;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// Each project's work a background cycle started and is still going, by project id (TASK-290, TASK-322). A cycle
    /// starts a project's work and does not wait for it, so one project's long run, analysis or verification never holds
    /// up another project's; a project whose work is still going is not started again, so nothing within a project
    /// overlaps itself. Waiting for the work never throws: a failure is logged, and a cancellation (shutdown) is an
    /// ordinary end.
    /// </summary>
    public sealed class ProjectWork(ILogger logger)
    {
        private readonly ConcurrentDictionary<string, Task> _work = new();

        /// <summary>
        /// Starts <paramref name="work"/> for the project unless its earlier work is still going; true when started.
        /// Only the cycle calls this, one at a time.
        /// </summary>
        public bool TryStart(string projectId, Func<Task> work)
        {
            if (_work.TryGetValue(projectId, out var running) && !running.IsCompleted)
                return false;
            _work[projectId] = RunAsync(projectId, work);
            return true;
        }

        /// <summary>Whether the project's work is still going.</summary>
        public bool IsRunning(string projectId) => _work.TryGetValue(projectId, out var running) && !running.IsCompleted;

        /// <summary>
        /// Completes when no work is left running, work started meanwhile included: a project's work starts its areas'
        /// work (TASK-321), which a single snapshot would miss.
        /// </summary>
        public async Task WhenIdleAsync()
        {
            while (_work.Values.Where(w => !w.IsCompleted).ToArray() is { Length: > 0 } running)
                await Task.WhenAll(running);
        }

        private async Task RunAsync(string projectId, Func<Task> work)
        {
            try
            {
                await work();
            }
            catch (OperationCanceledException)
            {
                // Shutdown: the work ends where it was
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Work for project {ProjectId} failed", projectId);
            }
        }
    }
}
