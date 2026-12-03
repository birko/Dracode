using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// A project's public preview for Warden (TASK-143, FEATURE-026 D23): its status, publish (a workspace folder holding
    /// index.html, copied as static files), unpublish, and keep (answering the 30-day reminder). Only the caller's projects.
    /// </summary>
    public class PreviewTool : Tool
    {
        private readonly Func<string, Project?> _findProject;
        private readonly Func<IReadOnlyList<(string Id, string Name)>> _visibleProjects;
        private readonly PreviewService _previews;

        /// <param name="findProject">A project by name or id.</param>
        /// <param name="visibleProjects">The caller's projects; any other reads as not found.</param>
        /// <param name="previews">The preview service.</param>
        public PreviewTool(Func<string, Project?> findProject, Func<IReadOnlyList<(string Id, string Name)>> visibleProjects,
            PreviewService previews)
        {
            _findProject = findProject;
            _visibleProjects = visibleProjects;
            _previews = previews;
        }

        public override string Name => "preview";

        public override string Description =>
            "Shows or changes a project's public preview: its built static files (a workspace folder holding index.html) " +
            "published at its own address on the preview domain, which anyone with the link can open. publish copies the " +
            "folder (the one used last, else a suggested build folder such as dist; name another with folder) and keeps the " +
            "address across republishes; nothing is built, and hidden files and links are left out. unpublish takes it down. " +
            "keep answers the 30-day reminder that it is still public. Publish only when the person asks for it.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = new[] { "status", "publish", "unpublish", "keep" },
                    description = "status, publish, unpublish or keep" },
                project = new { type = "string", description = "Name or ID of the project" },
                folder = new { type = "string", description = "publish: the folder of the workspace to publish, e.g. dist (optional)" }
            },
            required = new[] { "action", "project" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input,
            CancellationToken cancellationToken = default)
        {
            // Nothing here takes a cancellation token: PreviewService takes no token
            var action = input.TryGetValue("action", out var a) ? a?.ToString()?.Trim().ToLowerInvariant() : null;
            var name = input.TryGetValue("project", out var p) ? p?.ToString()?.Trim() : null;
            var folder = input.TryGetValue("folder", out var f) ? f?.ToString() : null;
            if (string.IsNullOrEmpty(name))
                return "Error: project is required";

            var project = _findProject(name);
            if (project == null || !_visibleProjects().Any(v => v.Id == project.Id))
                return $"Project '{name}' not found.";

            switch (action)
            {
                case "status":
                    if (!_previews.IsConfigured)
                        return "Previews are not set up on this server.";
                    if (project.Preview is not { } preview)
                    {
                        var suggested = _previews.SuggestFolder(project);
                        return $"'{project.Name}' is not published. " + (suggested == null
                            ? "No folder of its workspace holds an index.html yet."
                            : $"Publishing would use '{(suggested.Length == 0 ? "the workspace" : suggested)}'.");
                    }
                    return $"'{project.Name}' is published at {_previews.UrlOf(preview)} from " +
                           $"'{(preview.SourceFolder.Length == 0 ? "the workspace" : preview.SourceFolder)}', last on {preview.PublishedAt:u} " +
                           $"({preview.Files} file(s), {preview.Bytes:N0} bytes)." +
                           (preview.RemindAt is { } at ? $" Its next reminder is on {at:u}." : " Its reminder is waiting for keep.");
                case "publish":
                    var result = await _previews.PublishAsync(project.Id, string.IsNullOrWhiteSpace(folder) ? null : folder);
                    return result.Outcome == PreviewOutcome.Published ? result.Message : $"Not published: {result.Message}";
                case "unpublish":
                    if (project.Preview == null)
                        return $"'{project.Name}' is not published.";
                    await _previews.UnpublishAsync(project.Id);
                    return $"Unpublished '{project.Name}': its address no longer answers, and the next publish gets a new one.";
                case "keep":
                    return await _previews.KeepAsync(project.Id)
                        ? $"'{project.Name}''s preview stays public; the next reminder comes in 30 days."
                        : $"'{project.Name}' is not published.";
                default:
                    return "Error: action must be status, publish, unpublish or keep";
            }
        }
    }
}
