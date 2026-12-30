using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Tool for Dragon to approve project specifications.
    /// Changes project status from Prototype to New, allowing Wyvern to process it.
    /// </summary>
    public class ProjectApprovalTool : Tool
    {
        private readonly Func<string, bool>? _approveProject;
        private readonly Func<string, Task<Specification?>>? _loadSpecification;

        public ProjectApprovalTool(Func<string, bool>? approveProject, Func<string, Task<Specification?>>? loadSpecification = null)
        {
            _loadSpecification = loadSpecification;
            _approveProject = approveProject;
        }

        public override string Name => "approve_specification";

        public override string Description =>
            "Approves a project specification after user confirms it is correct. " +
            "This changes the project status from 'Prototype' to 'New', allowing Wyvern to start processing. " +
            "IMPORTANT: Only use this after explicitly asking the user if the specification is complete and correct.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                project_name = new
                {
                    type = "string",
                    description = "Name of the project to approve"
                },
                confirmation = new
                {
                    type = "string",
                    description = "User's confirmation response (must indicate approval)",
                    @enum = new[] { "yes", "confirmed", "approved", "correct", "looks good" }
                }
            },
            required = new[] { "project_name", "confirmation" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input, CancellationToken cancellationToken = default)
        {
            // Nothing here takes a cancellation token: approves the project through a synchronous callback
            if (_approveProject == null)
            {
                return "Error: Project approval is not configured.";
            }

            if (!input.TryGetValue("project_name", out var nameObj))
            {
                return "Error: project_name is required";
            }

            if (!input.TryGetValue("confirmation", out var confirmObj))
            {
                return "Error: confirmation is required. Ask the user to confirm the specification first.";
            }

            var projectName = nameObj.ToString() ?? "";
            var confirmation = confirmObj.ToString()?.ToLowerInvariant() ?? "";

            // Validate confirmation
            var validConfirmations = new[] { "yes", "confirmed", "approved", "correct", "looks good" };
            if (!validConfirmations.Contains(confirmation))
            {
                return $"Error: Invalid confirmation '{confirmation}'. User must explicitly confirm the specification is correct.";
            }

            try
            {
                var success = _approveProject(projectName);
                if (success)
                {
                    return $"✅ Project '{projectName}' has been approved!\n\n" +
                           "The specification is now ready for processing. Wyvern will analyze it and create tasks for the Kobolds.\n" +
                           await DraftsNoteAsync(projectName) +
                           "You can continue refining other projects or wait for the analysis to complete.";
                }
                else
                {
                    return $"Error: Could not approve project '{projectName}'. " +
                           "Make sure the project exists and is in 'Prototype' status.";
                }
            }
            catch (Exception ex)
            {
                return $"Error approving project: {ex.Message}";
            }
        }

        /// <summary>Which features stay out because they are still Draft (TASK-381), so the person can still say otherwise.</summary>
        private async Task<string> DraftsNoteAsync(string projectName)
        {
            if (_loadSpecification == null)
                return "";
            try
            {
                var drafts = (await _loadSpecification(projectName))?.Features.Where(f => f.Status == FeatureStatus.Draft).Select(f => f.Name).ToList();
                return drafts is not { Count: > 0 } ? "" :
                    $"⚠️ Still Draft, so NOT built: {string.Join(", ", drafts)}. Ask the user whether to build them now; if so, use " +
                    "`process_features` 'promote', then 'update_spec'.\n";
            }
            catch (ProjectFileUnreadableException)
            {
                return ""; // the project's error message names the file
            }
        }
    }
}
