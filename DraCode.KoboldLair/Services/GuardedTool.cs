using Birko.AI.Tools;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// A council tool that asks first whether its caller may run it (TASK-361). An agent's start hook cannot do this: one
    /// that throws ends the whole run, while a refusal here is the call's result, which the model passes on.
    /// </summary>
    public sealed class GuardedTool(Tool inner, Func<string, string?, string?> refuse) : Tool
    {
        public override string Name => inner.Name;
        public override string Description => inner.Description;
        public override object? InputSchema => inner.InputSchema;

        public override Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input, CancellationToken cancellationToken = default)
        {
            var action = input.TryGetValue("action", out var value) ? value?.ToString() : null;
            if (refuse(Name, action) is { } reason)
                return Task.FromResult($"Error: {reason}");
            inner.MessageCallback = MessageCallback;
            inner.Options = Options;
            return inner.ExecuteAsync(workingDirectory, input, cancellationToken);
        }

        /// <summary><paramref name="tools"/>, each asking <paramref name="refuse"/> (tool name, action; null lets it run).</summary>
        public static List<Tool> Guard(List<Tool> tools, Func<string, string?, string?>? refuse) =>
            refuse == null ? tools : tools.ConvertAll<Tool>(tool => new GuardedTool(tool, refuse));
    }
}
