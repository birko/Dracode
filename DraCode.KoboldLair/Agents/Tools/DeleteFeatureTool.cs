using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Services.EventSourcing;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Tool for deleting features from specifications. Only Draft features can be deleted.
    /// </summary>
    public class DeleteFeatureTool : Tool
    {
        private readonly Dictionary<string, Specification> _specifications;
        private readonly SpecificationEventService? _eventService;

        public DeleteFeatureTool(Dictionary<string, Specification> specifications, SpecificationEventService? eventService = null)
        {
            _specifications = specifications;
            _eventService = eventService;
        }

        public override string Name => "delete_feature";

        public override string Description =>
            "Delete a feature from a specification. Only features with 'Draft' status can be deleted. " +
            "Features that are Ready, InProgress, or Completed cannot be removed.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                specification_name = new
                {
                    type = "string",
                    description = "Name of the specification"
                },
                feature_name = new
                {
                    type = "string",
                    description = "Name of the feature to delete"
                },
                confirm = new
                {
                    type = "string",
                    description = "Type 'yes' to confirm deletion",
                    @enum = new[] { "yes" }
                }
            },
            required = new[] { "specification_name", "feature_name", "confirm" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input, CancellationToken cancellationToken = default)
        {
            // Nothing here takes a cancellation token: SpecificationService and the event service take no token
            if (!input.TryGetValue("specification_name", out var specNameObj))
                return "Error: specification_name is required";

            if (!input.TryGetValue("feature_name", out var featureNameObj))
                return "Error: feature_name is required";

            if (!input.TryGetValue("confirm", out var confirmObj) || confirmObj?.ToString()?.ToLower() != "yes")
                return "Error: confirmation required. Set confirm to 'yes' to delete.";

            var specName = specNameObj.ToString() ?? "";
            var featureName = featureNameObj.ToString() ?? "";

            if (!_specifications.TryGetValue(specName, out var spec))
                return $"Error: Specification '{specName}' not found.";

            // On what is on disk now, alone on the project (TASK-244)
            return await SpecificationService.EditAsync(spec, () => DeleteAsync(spec, specName, featureName));
        }

        private async Task<string> DeleteAsync(Specification spec, string specName, string featureName)
        {
            Feature? feature;
            bool removed;
            try
            {
                (feature, removed) = await SpecificationService.RemoveFeatureAsync(spec,
                    f => f.Name.Equals(featureName, StringComparison.OrdinalIgnoreCase), "User requested deletion", _eventService);
            }
            catch (Exception ex)
            {
                return $"Error: feature '{featureName}' was not deleted, its change could not be saved: {ex.Message}";
            }
            if (feature == null)
                return $"Error: Feature '{featureName}' not found in specification '{specName}'.";
            if (!removed)
                return $"Cannot delete feature '{featureName}': Status is '{feature.Status}'. " +
                       "Only features with 'Draft' status can be deleted. " +
                       "Features that are already being processed cannot be removed.";

            SendMessage("success", $"Feature deleted: {featureName}");
            return $"✅ Feature '{featureName}' has been deleted from specification '{specName}'.";
        }
    }
}
