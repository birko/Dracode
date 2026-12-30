using Birko.VersionControl.Git;
using System.Collections.Concurrent;
using Birko.AI;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Models.WebSocket;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Models.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// Ad-hoc run mode (TASK-039) — run a single Kobold against the caller's own working directory, with no
    /// project record. The directory is validated, <c>git init</c>'d (+ an initial snapshot) if it is not yet
    /// a repository, and a fresh worktree is created under <c>&lt;cwd&gt;/.koboldlair/.worktrees/r-&lt;runId&gt;/</c>.
    /// A Kobold is spawned there via <see cref="KoboldFactory"/> (agent type from the payload or auto-detected
    /// from the cwd's files), adopts the endpoint-owned <paramref name="runId"/> so the WebSocket transport
    /// already subscribed receives its telemetry, and on completion its edits are committed to the ad-hoc
    /// branch so the caller can later <c>git merge</c> them into the cwd. Runs are tracked only in memory,
    /// keyed by <c>runId</c> (off-registry); stale worktrees are pruned per-cwd before each new run.
    /// </summary>
    public sealed class AdHocRunModeHandler : IKoboldRunModeHandler
    {
        /// <summary>Ad-hoc worktrees older than this are pruned at the start of each run for the same cwd.</summary>
        public static readonly TimeSpan WorktreeRetention = TimeSpan.FromDays(7);

        private readonly KoboldFactory _koboldFactory;
        private readonly GitService _git;
        private readonly ProviderConfigurationService _providers;
        private readonly RunEvents _eventSource;
        private readonly ILogger<AdHocRunModeHandler> _logger;
        private readonly bool _requireCommandSandbox;
        private readonly int _maxIterations;

        /// <summary>Off-registry run tracking (criterion: "tracked off-registry by runId").</summary>
        private readonly ConcurrentDictionary<Guid, AdHocRun> _runs = new();

        public AdHocRunModeHandler(
            KoboldFactory koboldFactory,
            GitService git,
            ProviderConfigurationService providers,
            RunEvents eventSource,
            ILogger<AdHocRunModeHandler> logger,
            IOptions<KoboldLairConfiguration> config)
        {
            _requireCommandSandbox = config.Value.Security?.RequireCommandSandbox ?? false;
            _maxIterations = config.Value.Iterations?.MaxKoboldIterations ?? 100;
            _koboldFactory = koboldFactory;
            _git = git;
            _providers = providers;
            _eventSource = eventSource;
            _logger = logger;
        }

        public string Mode => "adhoc";

        /// <summary>Off-registry tracking is bounded so a long-lived server doesn't accumulate run records.</summary>
        private const int MaxAdhocRuns = 1000;

        /// <summary>An in-flight or finished ad-hoc run (kept only in memory). <c>running</c> until terminal.</summary>
        public sealed class AdHocRun
        {
            public required Guid RunId { get; init; }
            public required string Cwd { get; init; }
            public required string Branch { get; init; }
            public required string Worktree { get; init; }
            public required DateTime StartedAt { get; init; }
            /// <summary>Resolved once detection runs in the background; "(detecting)" until then.</summary>
            public string AgentType { get; set; } = "(detecting)";
            /// <summary>"running" while live; otherwise the Kobold's terminal status ("Done"/"Failed").</summary>
            public string Status { get; set; } = "running";
            public bool IsActive => Status == "running";
        }

        /// <summary>Snapshot of a tracked ad-hoc run, or null if unknown.</summary>
        public AdHocRun? GetRun(Guid runId) => _runs.TryGetValue(runId, out var r) ? r : null;

        public async Task<KoboldRunStartInfo> StartAsync(KoboldRunRequest request, Guid runId, KoboldCaller caller, CancellationToken ct)
        {
            var cwd = request.Cwd ?? request.WorkingDirectory;
            var prompt = request.Prompt ?? request.Task;
            ValidateRequest(cwd, prompt);

            // Fast, synchronous pre-flight only (so the caller gets an immediate 400 on obviously-bad input).
            var fullCwd = Path.GetFullPath(cwd!);
            if (!Directory.Exists(fullCwd))
                throw new InvalidOperationException($"cwd '{cwd}' does not exist");
            if (!await _git.IsGitInstalledAsync())
                throw new InvalidOperationException("git is not installed; /kobold ad-hoc mode requires git");

            // The worktree path + branch are deterministic from runId, so we report them immediately while the
            // heavy work (stale-prune, git init/snapshot, recursive agent-type detection, worktree creation,
            // and the Kobold run) happens on a background task — POST/WS must return without blocking (criterion:
            // "returns a runId immediately"). Setup failures surface as a terminal RunErrorEvent, not a throw.
            var branch = BranchName(runId);
            var worktreePath = WorktreePath(fullCwd, runId);
            var explicitAgentType = string.IsNullOrWhiteSpace(request.AgentType)
                ? null : request.AgentType!.Trim().ToLowerInvariant();

            _runs[runId] = new AdHocRun
            {
                RunId = runId, Cwd = fullCwd, Branch = branch, Worktree = worktreePath,
                StartedAt = DateTime.UtcNow, AgentType = explicitAgentType ?? "(detecting)"
            };
            PruneAdhocRuns();

            _ = Task.Run(() => RunAdhocAsync(runId, fullCwd, branch, worktreePath, prompt!, explicitAgentType),
                CancellationToken.None);

            return new KoboldRunStartInfo("adhoc", worktreePath);
        }

        /// <summary>
        /// The background body of an ad-hoc run: git scaffolding → Kobold execution → commit → the run's terminal event,
        /// published here and only after the commit, so a client told the run is complete finds its work on the branch
        /// (TASK-384). A failure before the Kobold ran removes the worktree and the branch; once it ran both are kept,
        /// with whatever could not be committed.
        /// </summary>
        private async Task RunAdhocAsync(Guid runId, string fullCwd, string branch, string worktreePath, string prompt, string? explicitAgentType)
        {
            string? createdPath = null;
            var branchCreated = false;
            Kobold? kobold = null;
            try
            {
                // Prune this cwd's stale ad-hoc worktrees, but never one a concurrent run is still using.
                await CleanupStaleWorktreesAsync(fullCwd, _git, WorktreeRetention, DateTime.UtcNow, ActiveWorktrees());

                // Validate/initialize the repo: auto git-init + initial snapshot when cwd is not yet a repository.
                await EnsureRepositoryAsync(_git, fullCwd);

                var agentType = explicitAgentType ?? DetectAgentType(fullCwd) ?? "coding";
                if (_runs.TryGetValue(runId, out var r)) r.AgentType = agentType;

                // The ad-hoc branch forks from the cwd's CURRENT HEAD (wherever the caller is), not a fixed
                // 'main' — intentional, so the caller merges the result back into the same context they ran from.
                if (!await _git.TryCreateBranchAsync(fullCwd, branch))
                    throw new InvalidOperationException($"failed to create ad-hoc branch '{branch}'");
                branchCreated = true;
                createdPath = await _git.TryCreateWorktreeAsync(fullCwd, branch, worktreePath)
                    ?? throw new InvalidOperationException($"failed to create worktree at '{worktreePath}'");

                // Spawn the Kobold in the worktree (its WorkingDirectory is the sandbox root for file ops).
                // Resolve the provider *type* + its config (decrypted key, model, baseUrl) — NOT the provider
                // name: a provider's name (e.g. "pi-zai") is a user-facing label and can differ from its
                // factory type (e.g. "zai"); the LLM factory is keyed by type.
                var (providerType, providerCfg, options) = _providers.GetProviderSettingsForKoboldAgentType(agentType, createdPath);
                kobold = _koboldFactory.CreateKobold(providerType, agentType, options, providerCfg);
                // Its commands get no server secrets and see only the worktree, as a project's do (TASK-350)
                kobold.Agent.CommandSandbox = ProjectCommandSandbox.ForAdHoc(fullCwd, createdPath, _requireCommandSandbox);
                kobold.AssignRunId(runId, endsRun: false); // already subscribed transports see telemetry under this id
                kobold.AssignTask(Guid.NewGuid(), prompt, projectId: null);

                _logger.LogInformation(
                    "/kobold ad-hoc run {RunId} starting: cwd={Cwd} agent={AgentType} branch={Branch}",
                    runId, fullCwd, agentType, branch);

                string? error = null;
                try
                {
                    await kobold.StartWorkingWithPlanAsync(planService: null, _maxIterations, cancellationToken: CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "/kobold ad-hoc run {RunId}: the Kobold failed", runId);
                    error = ex.Message;
                }
                if (kobold.Status != KoboldStatus.Done)
                    error ??= kobold.ErrorMessage ?? $"Run ended with status {kobold.Status}";

                if (await CommitWorkAsync(createdPath, prompt, runId, agentType) == CommitResult.Failed)
                    error = (error == null ? "" : error + " ") + $"The work could not be committed; its files are kept in {createdPath}";
                _logger.LogInformation("/kobold ad-hoc run {RunId} finished ({Status}): {Error}", runId, kobold.Status, error ?? "committed");

                EndRun(runId, kobold, error);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "/kobold ad-hoc run {RunId} failed", runId);

                // Don't orphan the worktree/branch — nothing else reclaims the branch, and the Kobold did not run, so
                // neither holds any work.
                if (createdPath != null)
                    try { await _git.TryRemoveWorktreeAsync(fullCwd, createdPath); }
                    catch (Exception cleanup) { _logger.LogWarning(cleanup, "ad-hoc run {RunId}: worktree cleanup failed", runId); }
                if (branchCreated)
                    try { await _git.TryDeleteBranchAsync(fullCwd, branch, force: true); }
                    catch (Exception cleanup) { _logger.LogWarning(cleanup, "ad-hoc run {RunId}: branch cleanup failed", runId); }

                EndRun(runId, kobold, ex.Message);
            }
            finally
            {
                if (kobold != null)
                    _koboldFactory.RemoveKobold(kobold.Id); // nothing else removes it, with its whole conversation
            }
        }

        private async Task<CommitResult> CommitWorkAsync(string worktree, string prompt, Guid runId, string agentType)
        {
            try
            {
                await _git.StageAllAsync(worktree);
                return await _git.CommitChangesAsync(worktree, CommitMessage(prompt, runId), authorName: $"Kobold-{agentType}", _logger);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "/kobold ad-hoc run {RunId}: the work could not be staged", runId);
                return CommitResult.Failed;
            }
        }

        /// <summary>Records the run's end, publishes its terminal event and completes it, so the pump and the registry finish.</summary>
        private void EndRun(Guid runId, Kobold? kobold, string? error)
        {
            if (_runs.TryGetValue(runId, out var run)) run.Status = error == null ? "Done" : "Failed";
            KoboldRunEvent end = error == null
                ? new RunCompletedEvent { FinalStatus = KoboldStatus.Done }
                : new RunErrorEvent { Message = error };
            _eventSource.Publish(end with { RunId = runId, KoboldId = kobold?.Id ?? Guid.Empty, AgentType = kobold?.AgentType ?? "" });
            _eventSource.CompleteRun(runId);
        }

        /// <summary>Normalized worktree paths of runs still live — never prune one of these.</summary>
        private IReadOnlySet<string> ActiveWorktrees() =>
            _runs.Values.Where(r => r.IsActive)
                .Select(r => NormalizePath(r.Worktree))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>Bounds memory: when over capacity, drop the oldest terminal (non-running) runs.</summary>
        private void PruneAdhocRuns()
        {
            if (_runs.Count <= MaxAdhocRuns) return;
            foreach (var stale in _runs.Values.Where(r => !r.IsActive)
                         .OrderBy(r => r.StartedAt).Take(_runs.Count - MaxAdhocRuns))
            {
                _runs.TryRemove(stale.RunId, out _);
            }
        }

        private static string NormalizePath(string path) =>
            Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        /// <summary>Validates the cwd + prompt are present. Pure (no IO) — unit-testable.</summary>
        public static void ValidateRequest(string? cwd, string? prompt)
        {
            if (string.IsNullOrWhiteSpace(cwd))
                throw new ArgumentException("ad-hoc mode requires 'cwd' (working directory)");
            if (string.IsNullOrWhiteSpace(prompt))
                throw new ArgumentException("ad-hoc mode requires 'prompt' (the task to run)");
        }

        /// <summary>The ad-hoc feature branch for a run.</summary>
        public static string BranchName(Guid runId) => $"kobold/adhoc-{runId:N}";

        /// <summary>The <c>.koboldlair/.worktrees</c> root under a cwd.</summary>
        public static string WorktreeRoot(string cwd) => Path.Combine(cwd, ".koboldlair", ".worktrees");

        /// <summary>The per-run worktree path: <c>&lt;cwd&gt;/.koboldlair/.worktrees/r-&lt;runId&gt;/</c>.</summary>
        public static string WorktreePath(string cwd, Guid runId) => Path.Combine(WorktreeRoot(cwd), $"r-{runId:N}");

        private static string CommitMessage(string prompt, Guid runId)
        {
            var firstLine = prompt.Split('\n', 2)[0].Trim();
            if (firstLine.Length > 72) firstLine = string.Concat(firstLine.AsSpan(0, 69), "...");
            return $"feat: {firstLine}\n\nKoboldLair ad-hoc run r-{runId:N}";
        }

        /// <summary>
        /// Ensures <paramref name="cwd"/> is a git repository with at least one commit. When it is not a repo,
        /// runs <c>git init</c>, seeds <c>.koboldlair/.gitignore</c> (so worktrees stay untracked in the parent
        /// tree and the snapshot always has content), and commits the existing files.
        /// </summary>
        public static async Task EnsureRepositoryAsync(GitService git, string cwd)
        {
            if (!await git.IsRepositoryAsync(cwd))
            {
                if (!await git.InitRepositoryAsync(cwd))
                    throw new InvalidOperationException($"failed to initialize a git repository at '{cwd}'");

                var koboldDir = Path.Combine(cwd, ".koboldlair");
                Directory.CreateDirectory(koboldDir);
                var gitignore = Path.Combine(koboldDir, ".gitignore");
                if (!File.Exists(gitignore))
                    await File.WriteAllTextAsync(gitignore, ".worktrees/\n");

                await git.StageAllAsync(cwd);
                await git.CommitChangesAsync(cwd, "chore: koboldlair initial snapshot", authorName: "KoboldLair");
            }

            if (string.IsNullOrEmpty(await git.GetHeadShaAsync(cwd)))
                throw new InvalidOperationException(
                    $"cwd '{cwd}' is a git repository with no commits; create an initial commit before running ad-hoc mode");
        }

        /// <summary>Agent type: explicit payload override → auto-detect from cwd files → general <c>coding</c>.</summary>
        public static string ResolveAgentType(string? requested, string cwd)
        {
            if (!string.IsNullOrWhiteSpace(requested)) return requested.Trim().ToLowerInvariant();
            return DetectAgentType(cwd) ?? "coding";
        }

        /// <summary>Auto-detects the dominant agent type from the files in <paramref name="cwd"/>, or null.</summary>
        public static string? DetectAgentType(string cwd)
        {
            try
            {
                // Read here, so a folder that cannot be read never fails the run; links are not followed
                var files = Directory.EnumerateFiles(cwd, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
                });
                return DetectAgentTypeFromExtensions(files.Where(f => !IsIgnoredPath(Path.GetRelativePath(cwd, f))).Select(Path.GetExtension));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Pure extension → agent-type vote tally (the most common mapped extension wins). Testable.</summary>
        public static string? DetectAgentTypeFromExtensions(IEnumerable<string?> extensions)
        {
            var votes = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var ext in extensions)
            {
                var agent = MapExtension(ext);
                if (agent is null) continue;
                votes[agent] = votes.GetValueOrDefault(agent) + 1;
            }
            return votes.Count == 0 ? null : votes.OrderByDescending(kv => kv.Value).First().Key;
        }

        private static string? MapExtension(string? ext) => (ext ?? "").ToLowerInvariant() switch
        {
            ".cs" => "csharp",
            ".ts" or ".tsx" => "typescript",
            ".js" or ".jsx" or ".mjs" or ".cjs" => "javascript",
            ".py" => "python",
            ".php" => "php",
            ".cpp" or ".cc" or ".cxx" or ".hpp" or ".hh" or ".c" or ".h" => "cpp",
            ".asm" or ".s" => "assembler",
            ".css" or ".scss" => "css",
            ".html" or ".htm" => "html",
            _ => null
        };

        /// <summary>Whether a path inside the working directory is not the caller's own code. Relative: where the directory itself lies says nothing.</summary>
        private static bool IsIgnoredPath(string relativePath)
        {
            var p = "/" + relativePath.Replace('\\', '/');
            return p.Contains("/.git/") || p.Contains("/.koboldlair/") || p.Contains("/node_modules/")
                || p.Contains("/bin/") || p.Contains("/obj/") || p.Contains("/dist/");
        }

        /// <summary>
        /// Removes ad-hoc worktrees under <c>&lt;cwd&gt;/.koboldlair/.worktrees</c> last modified more than
        /// <paramref name="maxAge"/> ago, skipping any in <paramref name="inUseWorktrees"/> (a live run's worktree
        /// must never be force-removed mid-execution) and any holding work that could not be committed. Idempotent; safe to call before every run. Pure-ish
        /// (filesystem + the injected <paramref name="git"/>) so tests can drive it with a controllable <paramref name="nowUtc"/>.
        /// </summary>
        public static async Task<int> CleanupStaleWorktreesAsync(
            string cwd, GitService git, TimeSpan maxAge, DateTime nowUtc, IReadOnlySet<string>? inUseWorktrees = null)
        {
            var root = WorktreeRoot(cwd);
            if (!Directory.Exists(root)) return 0;

            int removed = 0;
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (!Path.GetFileName(dir).StartsWith("r-", StringComparison.Ordinal)) continue;
                if (inUseWorktrees != null && inUseWorktrees.Contains(NormalizePath(dir))) continue;
                if (nowUtc - Directory.GetLastWriteTimeUtc(dir) <= maxAge) continue;
                if (File.Exists(Path.Combine(dir, ".git")) && await git.HasUncommittedChangesAsync(dir) != false) continue;
                if (await git.TryRemoveWorktreeAsync(cwd, dir)) removed++;
            }
            return removed;
        }
    }

    /// <summary>
    /// Project run mode (TASK-040) — run a single Kobold against an already-analyzed project task, reusing
    /// Drake's existing per-task flow (<see cref="Orchestrators.Drake.ExecuteTaskAsync"/>: worktree setup →
    /// summon → plan → execute → commit to the feature branch → cleanup). The run executes in the background
    /// and publishes telemetry under the endpoint-owned <c>runId</c> (via <c>Kobold.AssignRunId</c>), which the
    /// WebSocket transport is already subscribed to. It works through the area's one Drake, the pipeline's when it is there
    /// (TASK-384), so a task is run once whoever starts it. Per-project parallel-Kobold limits are enforced inside
    /// <c>SummonKoboldAsync</c>; project execution state is checked up front.
    /// </summary>
    public sealed class ProjectRunModeHandler : IKoboldRunModeHandler
    {
        private readonly IProjectRepository _projects;
        private readonly DrakeFactory _drakeFactory;
        private readonly RunEvents _eventSource;
        private readonly ILogger<ProjectRunModeHandler> _logger;
        private readonly int _maxIterations;

        public ProjectRunModeHandler(
            IProjectRepository projects,
            DrakeFactory drakeFactory,
            RunEvents eventSource,
            ILogger<ProjectRunModeHandler> logger,
            IOptions<KoboldLairConfiguration> config)
        {
            _maxIterations = config.Value.Iterations?.MaxKoboldIterations ?? 100;
            _projects = projects;
            _drakeFactory = drakeFactory;
            _eventSource = eventSource;
            _logger = logger;
        }

        public string Mode => "project";

        /// <summary>A named project is the caller's own, or any for an admin; no id at all is a bad request, said by the start.</summary>
        public bool TargetVisible(KoboldRunRequest request, KoboldCaller caller) =>
            string.IsNullOrWhiteSpace(request.ProjectId) || VisibleProject(request, caller) != null;

        private Project? VisibleProject(KoboldRunRequest request, KoboldCaller caller) =>
            !string.IsNullOrWhiteSpace(request.ProjectId) && _projects.GetById(request.ProjectId) is { } project
            && Birko.Communication.AspNetCore.OwnerAccess.CanAccess(caller.Sub, project.OwnerId, caller.IsAdmin)
                ? project
                : null;

        public async Task<KoboldRunStartInfo> StartAsync(KoboldRunRequest request, Guid runId, KoboldCaller caller, CancellationToken ct)
        {
            var project = VisibleProject(request, caller); // another owner's project is one that is not there (TASK-346)
            EnsureRunnable(project, request);

            // Find the area task-file that holds the task, its Drake, and the task + agent type.
            var (taskFilePath, area) = LocateTaskFile(project!, request.TaskId!);
            // The area's Drake, under the pipeline's name for it: a second one reset the tasks the first was running, and
            // each ran the other's (TASK-384). Held so the pipeline does not remove it under the run
            var drakeName = $"{project!.Name}:{area}";
            var hold = _drakeFactory.HoldDrake(drakeName, () => _drakeFactory.CreateDrake(
                taskFilePath: taskFilePath,
                drakeName: drakeName,
                specificationPath: project.Paths.Specification,
                projectId: project.Id));
            var drake = hold.Drake;

            TaskRecord task;
            string agentType;
            try
            {
                await drake.ReloadTasksFromFileAsync();

                var match = drake.GetUnassignedTasks()
                    .FirstOrDefault(t => string.Equals(t.Task.Id, request.TaskId, StringComparison.OrdinalIgnoreCase)
                        && !drake.IsTaskClaimed(t.Task.Id));
                if (match.Task is null)
                    throw new InvalidOperationException(
                        $"task '{request.TaskId}' is not an unassigned, ready task in project '{project.Name}' (already running/done, or blocked by dependencies)");

                (task, agentType) = match;
            }
            catch
            {
                await ReleaseAsync(hold, drakeName);
                throw;
            }

            // Run in the background; the Kobold publishes under runId (the endpoint is already subscribed).
            // The pump terminates when the event source completes the run or we publish a terminal error below.
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await drake.ExecuteTaskAsync(task, agentType, _maxIterations, runId: runId, cancellationToken: CancellationToken.None);
                    await EndRunAsync(runId, drake, task, result?.kobold);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "/kobold project run {RunId} (task {TaskId}) failed", runId, request.TaskId);
                    _eventSource.Publish(new RunErrorEvent { RunId = runId, Message = ex.Message });
                    _eventSource.CompleteRun(runId);
                }
                finally
                {
                    await ReleaseAsync(hold, drakeName);
                }
            }, CancellationToken.None);

            return new KoboldRunStartInfo("project", null);
        }

        /// <summary>
        /// Ends the run as its task ended, whatever happened (TASK-384), or the pump and the registry would wait on it for good:
        /// after the task's checks and commit, so a completed run's work is there; also when no Kobold was summoned, its
        /// planning failed before it started, or several worked its plan in parallel.
        /// </summary>
        private async Task EndRunAsync(Guid runId, Drake drake, TaskRecord task, Kobold? kobold)
        {
            KoboldRunEvent end;
            if (kobold is null)
            {
                end = new RunErrorEvent
                {
                    Message = task.Status != TaskStatus.Unassigned || drake.IsTaskClaimed(task.Id)
                        ? "the task is already being worked on, or is no longer waiting to be started"
                        : "kobold parallel limit reached for this project; try again shortly"
                };
            }
            else if (task.Status == TaskStatus.Done)
            {
                var plan = drake.PlanService is { } plans && drake.ProjectId is { } projectId
                    ? await plans.LoadPlanAsync(projectId, task.Id) ?? kobold.ImplementationPlan
                    : kobold.ImplementationPlan;
                end = new RunCompletedEvent
                {
                    FinalStatus = KoboldStatus.Done,
                    CompletedSteps = plan?.CompletedStepsCount ?? 0,
                    TotalSteps = plan?.Steps.Count ?? 0
                };
            }
            else
            {
                end = new RunErrorEvent
                {
                    Message = kobold.ErrorMessage ?? task.ErrorMessage ?? $"Run ended with its task {TaskLifecycle.State(task.Status)}"
                };
            }
            _eventSource.Publish(end with
            {
                RunId = runId, KoboldId = kobold?.Id ?? Guid.Empty, ProjectId = drake.ProjectId, TaskId = task.Id,
                AgentType = kobold?.AgentType ?? ""
            });
            _eventSource.CompleteRun(runId);
        }

        /// <summary>
        /// Lets the Drake go, and removes it when its area is finished and no run of anyone's is still ending in it: the
        /// pipeline does so too, but never comes to a project it does not work on.
        /// </summary>
        private async Task ReleaseAsync(DrakeFactory.DrakeHold hold, string drakeName)
        {
            hold.Dispose();
            if (!hold.Drake.HasClaimedTasks && DrakeExecutionService.AllFinished(hold.Drake.GetAllTasks()))
                await _drakeFactory.RemoveDrakeAsync(drakeName);
        }

        /// <summary>
        /// Validates the request can run: ids present, project exists, and its execution state is
        /// <see cref="ProjectExecutionState.Running"/> (Paused/Suspended/Cancelled are rejected). Pure — no IO.
        /// </summary>
        public static void EnsureRunnable(Project? project, KoboldRunRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.ProjectId))
                throw new ArgumentException("project mode requires 'projectId'");
            if (string.IsNullOrWhiteSpace(request.TaskId))
                throw new ArgumentException("project mode requires 'taskId'");
            if (project is null)
                throw new InvalidOperationException(IKoboldRunModeHandler.NotFoundMessage(request));
            if (project.ExecutionState != ProjectExecutionState.Running)
                throw new InvalidOperationException(
                    $"project '{project.Name}' is {project.ExecutionState}; resume it before running tasks");
        }

        /// <summary>Finds the project task-file (and its area key) that contains <paramref name="taskId"/>.</summary>
        private static (string TaskFilePath, string Area) LocateTaskFile(Project project, string taskId)
        {
            foreach (var (area, path) in project.Paths.TaskFiles)
            {
                var full = Path.GetFullPath(path);
                if (!File.Exists(full)) continue;

                var tracker = new TaskTracker();
                tracker.LoadFromFile(full);
                if (tracker.GetAllTasks().Any(t => string.Equals(t.Id, taskId, StringComparison.OrdinalIgnoreCase)))
                    return (full, area);
            }
            throw new InvalidOperationException($"task '{taskId}' not found in any task file of project '{project.Name}'");
        }
    }
}
