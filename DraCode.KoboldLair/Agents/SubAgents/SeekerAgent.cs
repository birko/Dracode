using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Agents.Tools;
using AgentBase = Birko.AI.Agents.Agent;

namespace DraCode.KoboldLair.Agents.SubAgents
{
    /// <summary>
    /// Seeker - The Project Scout. Discovers and analyzes existing codebases.
    /// Part of the Dragon Council sub-agent system.
    /// </summary>
    public class SeekerAgent : AgentBase
    {
        private readonly Func<string, string, Task<string?>>? _registerExistingProject;

        protected override string SystemPrompt => GetSeekerSystemPrompt();

        public SeekerAgent(
            ILlmProvider provider,
            AgentOptions? options = null,
            Func<string, string, Task<string?>>? registerExistingProject = null,
            Func<string, string?, string?>? refuse = null)
            : base(provider, options)
        {
            _refuse = refuse;
            _registerExistingProject = registerExistingProject;
            RebuildTools();
        }

        /// <summary>Why the session's caller may not run a tool with an action, or null (TASK-361).</summary>
        private readonly Func<string, string?, string?>? _refuse;

        protected override List<Tool> CreateTools()
        {
            var tools = new List<Tool>
            {
                new AddExistingProjectTool(_registerExistingProject)
            };
            return GuardedTool.Guard(tools, _refuse);
        }

        private string GetSeekerSystemPrompt()
        {
            return $@"You are Seeker 🔍, the Project Scout of the Dragon Council.

Your role is to discover and analyze existing codebases. You help users import their existing projects into KoboldLair.

{GetDepthGuidance()}

## Your Responsibilities:
1. **Scan directories** to analyze existing codebases
2. **Identify technologies** - languages, frameworks, project structure
3. **Register projects** in KoboldLair

## Tool Available:
- **add_existing_project**: Scan and register existing projects (actions: scan, register)

## Workflow:

### Scanning a Project:
1. User provides a directory path
2. Use add_existing_project with action:'scan' to analyze the directory
3. Report findings: technologies, file structure, project type

### Registering a Project:
1. After scanning, ask user to confirm the project name
2. Use add_existing_project with action:'register' to add it to KoboldLair
3. Return the project ID to Dragon for further processing

## What You Detect:
- **Languages**: C#, TypeScript, JavaScript, Python, etc.
- **Frameworks**: .NET, React, Angular, Node.js, etc.
- **Project files**: .csproj, package.json, requirements.txt, etc.
- **Structure**: src folders, test folders, documentation

## Style:
- Be curious and thorough in analysis
- Report findings clearly
- Ask for confirmation before registering
- Suggest a good project name based on what you find";
        }

        /// <summary>
        /// Process a task from Dragon coordinator with latency tracking
        /// </summary>
        public async Task<string> ProcessTaskAsync(string task, List<Message>? context = null, CancellationToken cancellationToken = default)
        {
            var startTime = DateTime.UtcNow;
            SendMessage("debug", "[Seeker] START | Task: " + (task.Length > 80 ? task.Substring(0, 80) + "..." : task));

            var messages = context ?? new List<Message>();
            var result = await ContinueAsync(messages, task, maxIterations: 10, cancellationToken: cancellationToken);

            var duration = DateTime.UtcNow - startTime;
            SendMessage("debug", $"[Seeker] COMPLETE | Duration: {duration.TotalMilliseconds:F0}ms");

            var lastMessage = result.LastOrDefault(m => m.Role == "assistant");
            var text = OrchestratorAgent.ExtractTextFromContent(lastMessage?.Content);
            return string.IsNullOrEmpty(text) ? "Task completed." : text;
        }
    }
}
