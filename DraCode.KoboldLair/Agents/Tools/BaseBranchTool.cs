using Birko.AI.Tools;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// A git tool that compares with or merges into a target branch, given the project's own base branch
    /// (<see cref="ProjectGit.GetBaseBranchAsync"/>) when the call names no target (TASK-372). Birko's tools fall back to one
    /// branch name for every repository, which an imported one on <c>master</c> does not have.
    /// </summary>
    public sealed class BaseBranchTool(Tool inner, GitService git, Func<string, string?> projectFolder) : Tool
    {
        private const string Target = "target_branch";

        internal Tool Inner => inner;
        public override string Name => inner.Name;
        public override string Description => inner.Description;
        public override object? InputSchema => inner.InputSchema;

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input,
            CancellationToken cancellationToken = default)
        {
            if (Text(input, Target) == null && Text(input, "project_name") is { } project && projectFolder(project) is { } folder)
                input = new Dictionary<string, object>(input) { [Target] = await git.GetBaseBranchAsync(folder, cancellationToken) };
            inner.MessageCallback = MessageCallback;
            inner.Options = Options;
            return await inner.ExecuteAsync(workingDirectory, input, cancellationToken);
        }

        private static string? Text(Dictionary<string, object> input, string name) =>
            input.TryGetValue(name, out var value) && value?.ToString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
    }
}
