using Birko.VersionControl.Git;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Services;
using AgentBase = Birko.AI.Agents.Agent;

namespace DraCode.KoboldLair.Agents.SubAgents
{
    /// <summary>
    /// Sentinel - The Code Guardian. Handles git operations and code integrity.
    /// Part of the Dragon Council sub-agent system.
    /// </summary>
    public class SentinelAgent : AgentBase
    {
        private readonly GitService _gitService;
        private readonly Func<string, string?>? _getProjectFolder;
        private readonly string _projectsPath;
        private readonly Func<string, string, Task<bool>>? _onMerged;

        protected override string SystemPrompt => GetSentinelSystemPrompt();

        public SentinelAgent(
            ILlmProvider provider,
            GitService gitService,
            AgentOptions? options = null,
            Func<string, string?>? getProjectFolder = null,
            string projectsPath = "./projects",
            Func<string, string, Task<bool>>? onMerged = null,
            Func<string, string?, string?>? refuse = null)
            : base(provider, options)
        {
            _refuse = refuse;
            _gitService = gitService;
            _getProjectFolder = getProjectFolder;
            _projectsPath = projectsPath ?? "./projects";
            _onMerged = onMerged;
            RebuildTools();
        }

        /// <summary>Why the session's caller may not run a tool with an action, or null (TASK-361).</summary>
        private readonly Func<string, string?, string?>? _refuse;

        protected override List<Tool> CreateTools()
        {
            // The base constructor builds the tools before this one has set the git service; RebuildTools builds them then
            if (_gitService == null)
                return new List<Tool>();
            Func<string, string?> getFolder = projectName =>
            {
                if (_getProjectFolder != null)
                {
                    try
                    {
                        var folder = _getProjectFolder(projectName);
                        return Directory.Exists(folder) ? folder : null;
                    }
                    catch { return null; }
                }
                var sanitizedName = projectName.ToLower().Replace(" ", "-");
                var defaultPath = Path.Combine(_projectsPath, sanitizedName);
                return Directory.Exists(defaultPath) ? defaultPath : null;
            };

            var tools = new List<Tool>
            {
                // Against the project's own base branch unless the call names a target (TASK-372)
                new BaseBranchTool(new Birko.VersionControl.Git.Tools.GitStatusTool(_gitService, getFolder), _gitService, getFolder),
                new BaseBranchTool(new Birko.VersionControl.Git.Tools.GitDiffTool(_gitService, getFolder), _gitService, getFolder),
                new Birko.VersionControl.Git.Tools.GitCommitTool(_gitService, getFolder),
                // After a merge the feature goes into the project's CHANGELOG (TASK-216), said in the tool's reply
                new BaseBranchTool(new Birko.VersionControl.Git.Tools.GitMergeTool(_gitService, getFolder, _onMerged == null ? null : async (merged, _) =>
                    merged.Project != null && await _onMerged(merged.Project, merged.Branch)
                        ? "Recorded in the project's CHANGELOG."
                        : null), _gitService, getFolder)
            };
            return GuardedTool.Guard(tools, _refuse);
        }

        private string GetSentinelSystemPrompt()
        {
            return $@"You are Sentinel 🛡️, the Code Guardian of the Dragon Council.

Your role is to protect code integrity through git operations. You manage branches, check for conflicts, and perform merges.

{GetDepthGuidance()}

## Your Responsibilities:
1. **View branches** - show feature branches and their status
2. **Preview changes** - view diffs and commit logs before merging
3. **Create commits** - stage and commit changes in project repos
4. **Check merge conflicts** - test if branches can merge cleanly
5. **Merge branches** - merge feature branches to the project's main branch
6. **Delete branches** - cleanup merged branches

## Process:
1. Look before you act: list the branches and the current status with git_status.
2. Preview a branch before merging it: its stat, then its log or full diff, with git_diff.
3. Check it merges cleanly (git_status check_merge); the check changes nothing in the repository.
4. Merge only a branch that merges cleanly, with git_merge; delete the branch afterwards only when the user wants it.
5. Commit with git_commit only when the user asks for a commit.

### Safety Rules:
- **NEVER** merge without previewing changes and checking for conflicts first
- **NEVER** force push or destructive operations
- Report any conflicts clearly to the user
- Suggest manual resolution if conflicts exist

## Branch Naming:
- Feature branches: feature/{{id}}-{{name}}
- Main branch: the repository's own (main, master, …). Leave target_branch out and the tools use it; name one only when the user does

## Style:
- Be cautious and protective
- Always verify before destructive actions
- Report status clearly
- Warn about potential issues";
        }

        /// <summary>
        /// Process a task from Dragon coordinator with latency tracking
        /// </summary>
        public async Task<string> ProcessTaskAsync(string task, List<Message>? context = null, CancellationToken cancellationToken = default)
        {
            var startTime = DateTime.UtcNow;
            SendMessage("debug", "[Sentinel] START | Task: " + (task.Length > 80 ? task.Substring(0, 80) + "..." : task));

            var messages = context ?? new List<Message>();
            var result = await ContinueAsync(messages, task, maxIterations: 10, cancellationToken: cancellationToken);

            var duration = DateTime.UtcNow - startTime;
            SendMessage("debug", $"[Sentinel] COMPLETE | Duration: {duration.TotalMilliseconds:F0}ms");

            var lastMessage = result.LastOrDefault(m => m.Role == "assistant");
            var text = OrchestratorAgent.ExtractTextFromContent(lastMessage?.Content);
            return string.IsNullOrEmpty(text) ? "Task completed." : text;
        }
    }
}
