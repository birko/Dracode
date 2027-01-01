using System.Diagnostics;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// Runs one verification step against a project (TASK-179): in the project's code folder
    /// (<see cref="ProjectWorkspace"/>, plus the step's <c>WorkingDirectory</c>), under the shell
    /// <see cref="VerificationShell"/> picks.
    /// </summary>
    public static class VerificationCheckRunner
    {
        /// <summary>
        /// The step's result; a failure to run it is a failed check. A server stop is neither: it throws
        /// <see cref="OperationCanceledException"/> (TASK-358), also when the step ended by itself while the server was
        /// stopping, as Ctrl+C reaches the step's process too.
        /// </summary>
        public static async Task<VerificationCheck> RunAsync(
            Project project, VerificationStepDefinition step, int defaultTimeoutSeconds, CancellationToken stoppingToken,
            bool requireCommandSandbox = false)
        {
            var check = new VerificationCheck
            {
                CheckType = step.CheckType,
                Command = step.Command,
                Priority = Enum.TryParse<VerificationCheckPriority>(step.Priority, ignoreCase: true, out var priority)
                    ? priority
                    : VerificationCheckPriority.Medium,
                ExecutedAt = DateTime.UtcNow
            };

            var workspace = ProjectWorkspace.For(project);
            var workingDir = string.IsNullOrEmpty(step.WorkingDirectory)
                ? workspace
                : Path.Combine(workspace, step.WorkingDirectory);

            var stopwatch = Stopwatch.StartNew();
            try
            {
                if (!Directory.Exists(workingDir))
                    throw new DirectoryNotFoundException($"Working directory not found: {workingDir}");

                var timeout = step.TimeoutSeconds > 0 ? step.TimeoutSeconds : defaultTimeoutSeconds;
                var (exitCode, output, timedOut) = await RunCommandAsync(project, step.Command, workingDir, timeout, requireCommandSandbox, stoppingToken);
                stoppingToken.ThrowIfCancellationRequested();

                check.ExitCode = exitCode;
                check.Output = output;
                check.Passed = !timedOut && EvaluateSuccessCriteria(step.SuccessCriteria, exitCode, output);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                check.ExitCode = -1;
                check.Output = $"Error executing check: {ex.Message}";
                check.Passed = false;
            }
            finally
            {
                stopwatch.Stop();
                check.DurationSeconds = stopwatch.Elapsed.TotalSeconds;
            }

            return check;
        }

        private static async Task<(int exitCode, string output, bool timedOut)> RunCommandAsync(
            Project project, string command, string workingDir, int timeoutSeconds, bool requireCommandSandbox,
            CancellationToken stoppingToken)
        {
            // A step is an LLM's command like a Kobold's: it runs in the project's sandbox (TASK-245)
            var result = await VerificationShell.RunAsync(ProjectCommandSandbox.For(project, requireCommandSandbox), command,
                workingDir, timeoutSeconds, stoppingToken);

            var output = string.Join("\n", new[] { result.StandardOutput, result.StandardError }.Where(o => o.Length > 0));
            if (result.TimedOut)
                output += $"\n[TIMEOUT: Process killed after {timeoutSeconds}s]";
            return (result.ExitCode, output, result.TimedOut);
        }

        private static bool EvaluateSuccessCriteria(string criteria, int exitCode, string output)
        {
            if (criteria == "exit_code_0")
                return exitCode == 0;

            if (criteria.StartsWith("contains:", StringComparison.OrdinalIgnoreCase))
                return output.Contains(criteria["contains:".Length..], StringComparison.OrdinalIgnoreCase);

            if (criteria.StartsWith("not_contains:", StringComparison.OrdinalIgnoreCase))
                return !output.Contains(criteria["not_contains:".Length..], StringComparison.OrdinalIgnoreCase);

            return exitCode == 0;
        }
    }
}
