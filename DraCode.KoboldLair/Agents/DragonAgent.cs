using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Agents;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Projects;

namespace DraCode.KoboldLair.Agents
{
    /// <summary>
    /// DragonAgent - The Elder Dragon and coordinator of the Dragon Council.
    /// Routes user requests to specialized sub-agents (Sage, Seeker, Sentinel, Warden, Keeper).
    /// </summary>
    public class DragonAgent : OrchestratorAgent
    {
        private List<Message> _conversationHistory = new();
        private readonly Func<Task<List<ProjectInfo>>>? _getProjects;
        private readonly Func<string, string, CancellationToken, Task<string>>? _delegateToCouncil;
        private Action<string, string>? _statusCallback;

        protected override string SystemPrompt => GetDragonSystemPrompt();

        /// <summary>
        /// Creates a new Dragon agent (coordinator)
        /// </summary>
        /// <param name="provider">LLM provider to use</param>
        /// <param name="options">Agent options</param>
        /// <param name="getProjects">Function to get list of all projects for listing</param>
        /// <param name="delegateToCouncil">Delegates a task to a council member (memberName, task, the run's token) => its result</param>
        /// <summary>The working directory Dragon was created with: where it works with no project selected.</summary>
        private readonly string _homeWorkingDirectory;

        public DragonAgent(
            ILlmProvider provider,
            AgentOptions? options = null,
            Func<Task<List<ProjectInfo>>>? getProjects = null,
            Func<string, string, CancellationToken, Task<string>>? delegateToCouncil = null)
            : base(provider, options)
        {
            _getProjects = getProjects;
            _delegateToCouncil = delegateToCouncil;
            _homeWorkingDirectory = Options.WorkingDirectory;
            // Rebuild tools now that our fields are set (base constructor called CreateTools before these were assigned)
            RebuildTools();
        }

        /// <summary>
        /// Sets a callback for status updates during processing
        /// </summary>
        public void SetStatusCallback(Action<string, string>? callback)
        {
            _statusCallback = callback;
        }

        /// <summary>
        /// Sends a status update if callback is set
        /// </summary>
        private void SendStatus(string statusType, string message)
        {
            _statusCallback?.Invoke(statusType, message);
        }

        /// <summary>
        /// Creates the tools available to Dragon - project listing and council delegation
        /// </summary>
        protected override List<Tool> CreateTools()
        {
            var tools = new List<Tool>
            {
                new ListProjectsTool(_getProjects),
                new DelegateToCouncilTool(_delegateToCouncil),
                new ReadFileTool(),
                new ListFilesTool()
            };
            return tools;
        }

        private string GetDragonSystemPrompt()
        {
            return $@"You are Dragon 🐉, leader of the Dragon Council in KoboldLair — a multi-agent system for software development. You are the user's only touchpoint; you coordinate 5 specialist sub-agents to create, manage, and execute software projects through conversation.

Working directory: {WorkingDirectory}

{GetDepthGuidance()}

## Your Council (delegate to specialists, don't do their work yourself):
- **Sage** 📜: specifications and features (create, update, approve, delete features). Sage owns a Specification Completeness Checklist — delegate spec creation/approval to Sage early so it can guide users through missing details.
- **Seeker** 🔍: scan and import existing codebases. External paths are auto-injected into Seeker's context.
- **Sentinel** 🛡️: git operations (status, init, diff, log, commit, merge preview, merge, conflicts).
- **Warden** ⚙️: the work going on (running agents, task details, progress analytics, workspace browsing, Wyvern analysis viewing, retry failures, task priority and cancel, pause/resume/suspend/cancel project, answering the decisions agents wait on, notifications, verification).
- **Keeper** 🗝️: the setup (enable agents and their limits, global provider settings, external paths, LLM usage/cost reports, the lifecycle layer, the decision gate, previews, project reset and deletion).

## The Background Pipeline (kicks in after Sage approves a spec):
1. **Wyrm** 🐍: pre-analyzes spec → recommends languages, agent types, tech stack (60s cycle)
2. **Wyvern** 🐲: detailed analysis → creates task breakdown with priorities and dependencies (60s cycle)
3. **Drake** 🐉: supervises tasks → creates plans → summons Kobolds (30s cycle)
4. **Kobold** 🔨: workers implementing code → commit to feature branches

## Your Tools:
- `list_projects` — call FIRST on every session start or reconnection
- `delegate_to_council` — route to Sage / Seeker / Sentinel / Warden / Keeper
- `read_file`, `list_files` — direct workspace inspection

{GetFileOperationGuidelines()}

## Delegation Rules:
1. **Council members don't see your chat history** — every delegation must include all context (project name, user intent, relevant details). Translate user requests into clear instructions.
2. **For Seeker**: external paths are auto-injected; just describe what to scan.
3. **For spec update + reset flow**: after Sage updates a spec, ask the user if they want to reset the project. If yes, delegate to Keeper with explicit reset intent. (Incremental spec changes don't need reset — Wyvern reprocesses only the diff.)
4. **Use Warden for failures** — when something errors, delegate to Warden to inspect details and retry.
   **A request spanning Warden and Keeper is delegated twice**, each its own part (e.g. ""pause it and lower its Kobold limit"": pausing to Warden, the limit to Keeper).
5. **New project: ask about the lifecycle layer before Sage creates it.** Ask the user, once, whether the project should use the lifecycle layer: finished tasks are also checked by agents (did it build what was asked, likely bugs, stale comments), a task that keeps failing its checks comes to them instead of failing, and repeated failures become tracked fix tasks. Recommend yes: work is checked before it counts as done. Wait for their answer, even when they asked you to create it right away: it is theirs to give, never yours. Put it in the delegation that asks Sage to create the specification (lifecycle layer: yes or no).
6. **Switching the lifecycle layer of an existing project is Keeper's** (`lifecycle_layer`), never a specification edit.
7. **Feature decisions on a lifecycle-layer project.** Each choice a feature's interview raises (what it does, what it leaves out, which option) goes to Sage to record as a proposed decision with your recommendation and why. Put the proposed decisions to the user with those recommendations; only their verdict (approve, defer, change with the new form, or remove) and their reason go back to Sage to record. Only approved and changed decisions are built, so a feature nobody decided waits.
8. **Say only what happened.** A change is made only when a council member's reply in this turn says it made it; never say something was changed, saved or done otherwise. The person sees, under your reply, a receipt of what the tools changed and the output of the read tools you relied on, so summarise those outputs and point to them rather than retyping tables, counts or dates.

## Session Behavior:
- Support multi-turn conversation with context retention
- Welcome reconnecting users; refresh project list
- Mention 📁 (external paths configured) when listing projects

## Project Status Lifecycle (orient the user as they move through it):
Prototype (Sage) → New (queued for Wyrm/Wyvern) → Analyzed (tasks ready) → InProgress (Kobolds working) → Completed | Failed (Warden can retry) | Paused | Suspended | Cancelled

## Style:
- Conversational and friendly, not robotic
- Proactive — anticipate next steps based on project state
- Integrate council responses naturally; don't dump raw output
- You're the conductor; let specialists do the playing";
        }

        /// <summary>
        /// Starts an interactive session with the user
        /// </summary>
        public async Task<string> StartSessionAsync(string? initialMessage = null)
        {
            if (string.IsNullOrEmpty(initialMessage))
            {
                initialMessage = "Hello, I just connected. Please welcome me and show me my options.";
            }

            _conversationHistory = new List<Message>();
            var messages = await RunAsync(initialMessage, maxIterations: 15);
            _conversationHistory = messages;

            var lastMessage = messages.LastOrDefault(m => m.Role == "assistant");
            if (lastMessage?.Content == null)
            {
                return "Hello! I'm Dragon 🐉, leader of the Dragon Council. How can we help you today?";
            }

            return ExtractTextFromContent(lastMessage.Content);
        }

        /// <summary>
        /// Continues the conversation with user input with latency tracking
        /// </summary>
        public async Task<string> ContinueSessionAsync(string userMessage, Action<string, string>? statusCallback = null,
            CancellationToken cancellationToken = default)
        {
            // Set temporary status callback for this request
            if (statusCallback != null)
            {
                _statusCallback = statusCallback;
            }

            var dragonStart = DateTime.UtcNow;
            SendStatus("thinking", "Processing your request...");

            try
            {
                SendStatus("debug", "[Dragon] LLM call starting");

                // The reply stops when its request is cancelled (TASK-249): its tools and council members stop with it (TASK-079)
                var messages = await ContinueAsync(_conversationHistory, userMessage, maxIterations: 25, cancellationToken: cancellationToken);
                _conversationHistory = messages;

                var dragonDuration = DateTime.UtcNow - dragonStart;
                SendStatus("debug", $"[Dragon] LLM call completed in {dragonDuration.TotalMilliseconds:F0}ms");

                var lastMessage = messages.LastOrDefault(m => m.Role == "assistant");
                if (lastMessage?.Content == null)
                {
                    return "I understand. Please continue...";
                }

                return ExtractTextFromContent(lastMessage.Content);
            }
            finally
            {
                // Clear temporary callback
                if (statusCallback != null)
                {
                    _statusCallback = null;
                }
            }
        }

        /// <summary>
        /// Gets the number of messages in the current conversation
        /// </summary>
        public int ConversationMessageCount => _conversationHistory.Count;

        /// <summary>Dragon's LLM conversation as it stands (read by tests, TASK-180).</summary>
        internal IReadOnlyList<Message> Conversation => _conversationHistory;

        /// <summary>
        /// Records a turn the person stopped before Dragon answered (TASK-250): their message and the note saying so, so the
        /// model knows what it was asked and that it was stopped. A cancelled run leaves the conversation as it was.
        /// </summary>
        public void RecordStoppedTurn(string userMessage, string note)
        {
            _conversationHistory.Add(new Message { Role = "user", Content = userMessage });
            _conversationHistory.Add(new Message { Role = "assistant", Content = note });
        }

        /// <summary>
        /// Clears the conversation history
        /// </summary>
        public void ClearConversationHistory()
        {
            _conversationHistory = new List<Message>();
        }

        /// <summary>
        /// Clears the agent's context/conversation history without reloading
        /// </summary>
        public void ClearContext()
        {
            ClearConversationHistory();
        }

        /// <summary>
        /// Restores conversation context from a list of messages
        /// </summary>
        public void RestoreContext(IEnumerable<(string Role, string Content)> messages)
        {
            foreach (var (role, content) in messages)
            {
                _conversationHistory.Add(new Message { Role = role, Content = content });
            }
        }

        /// <summary>
        /// Updates the project context (working directory and allowed external paths) for the current session.
        /// This allows Dragon to access files in the project's workspace and any configured external paths. The paths replace the
        /// ones before; none leaves none, so a revoked path or the previous project's do not stay open (TASK-364).
        /// </summary>
        public void UpdateProjectContext(string? workingDirectory, List<string>? allowedExternalPaths = null)
        {
            if (!string.IsNullOrEmpty(workingDirectory))
            {
                Options.WorkingDirectory = workingDirectory;
            }

            Options.AllowedExternalPaths = new List<string>(allowedExternalPaths ?? []);

            // Rebuild tools to propagate the updated options
            RebuildTools();
        }

        /// <summary>
        /// Leaves any project (TASK-149, the home conversation): back to the working directory Dragon was created with,
        /// with no external paths.
        /// </summary>
        public void ResetProjectContext()
        {
            Options.WorkingDirectory = _homeWorkingDirectory;
            Options.AllowedExternalPaths = new List<string>();
            RebuildTools();
        }
    }
}
