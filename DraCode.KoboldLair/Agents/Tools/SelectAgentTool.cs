using Birko.AI.Tools;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// The Wyrm delegator's one tool. A selection goes to the delegator run that opened the current <see cref="Capture"/>
    /// (TASK-298): two tasks sent over <c>/wyvern</c> at once run two delegators, so the result is held per run, never in
    /// process-wide state, as <see cref="CreateImplementationPlanTool"/> holds its plan.
    /// </summary>
    public class SelectAgentTool : Tool
    {
        /// <summary>The agent type one delegator run selected; null until the model calls the tool.</summary>
        public sealed class SelectionCapture : IDisposable
        {
            private readonly SelectionCapture? _outer;

            internal SelectionCapture(SelectionCapture? outer) => _outer = outer;

            public string? AgentType { get; internal set; }
            public string? Reasoning { get; internal set; }
            public string? DelegatedTask { get; internal set; }

            public void Dispose() => _current.Value = _outer;
        }

        private static readonly AsyncLocal<SelectionCapture?> _current = new();

        /// <summary>
        /// Starts collecting the selection for the calling run. It flows with the run's awaits into the tool call, and a
        /// run started at the same time gets its own.
        /// </summary>
        public static SelectionCapture Capture() => _current.Value = new SelectionCapture(_current.Value);

        private readonly string _provider;
        private readonly Dictionary<string, string>? _config;

        public SelectAgentTool(string provider, Dictionary<string, string>? config)
        {
            _provider = provider;
            _config = config;
        }

        public override string Name => "select_agent";

        public override string Description => @"Select and instantiate the most appropriate specialized agent for the given task.

Parameters:
- agent_type (required): The type of agent to create. Must be one of: 'coding', 'csharp', 'cpp', 'assembler', 'javascript', 'typescript', 'css', 'html', 'react', 'angular', 'diagramming'
- reasoning (required): Brief explanation of why this agent was chosen (1-2 sentences)
- task (required): The original task description to pass to the selected agent

Returns: Information about the selected agent and confirmation that it will handle the task.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                agent_type = new
                {
                    type = "string",
                    description = "The type of specialized agent to instantiate. Must be one of: 'coding', 'csharp', 'cpp', 'assembler', 'javascript', 'typescript', 'css', 'html', 'react', 'angular', 'diagramming'"
                },
                reasoning = new
                {
                    type = "string",
                    description = "Brief explanation of why this agent type was selected (1-2 sentences)"
                },
                task = new
                {
                    type = "string",
                    description = "The task description to pass to the selected agent"
                }
            },
            required = new[] { "agent_type", "reasoning", "task" }
        };

        public override Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> arguments, CancellationToken cancellationToken = default)
        {
            // Nothing here takes a cancellation token: validates the agent type and records the selection
            try
            {
                if (!arguments.TryGetValue("agent_type", out var agentTypeObj) || agentTypeObj == null)
                {
                    return Task.FromResult("Error: 'agent_type' parameter is required");
                }

                if (!arguments.TryGetValue("reasoning", out var reasoningObj) || reasoningObj == null)
                {
                    return Task.FromResult("Error: 'reasoning' parameter is required");
                }

                if (!arguments.TryGetValue("task", out var taskObj) || taskObj == null)
                {
                    return Task.FromResult("Error: 'task' parameter is required");
                }

                var agentType = agentTypeObj.ToString()!;
                var reasoning = reasoningObj.ToString()!;
                var task = taskObj.ToString()!;

                // Validate agent type using shared validator
                if (!AgentTypeValidator.IsValid(agentType))
                {
                    return Task.FromResult($"Error: Invalid agent_type '{agentType}'. Must be one of: {AgentTypeValidator.GetValidTypesString()}");
                }

                // Normalize to lowercase
                agentType = agentType.ToLowerInvariant();

                if (_current.Value is { } capture)
                {
                    capture.AgentType = agentType;
                    capture.Reasoning = reasoning;
                    capture.DelegatedTask = task;
                }

                var result = $@"✓ Agent Selection Complete

Selected Agent: {agentType}
Reasoning: {reasoning}

The {agentType} agent is the best choice for this task.
Task will be delegated to the {agentType} agent for execution.

Original Task: {(task.Length > 200 ? task.Substring(0, 200) + "..." : task)}

To execute this selection, the system will now instantiate the {agentType} agent and pass it the task.";

                return Task.FromResult(result);
            }
            catch (Exception ex)
            {
                return Task.FromResult($"Error selecting agent: {ex.Message}");
            }
        }
    }
}
