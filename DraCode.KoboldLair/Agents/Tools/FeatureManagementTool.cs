using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Services.EventSourcing;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Tool for managing features within specifications
    /// </summary>
    public class FeatureManagementTool : Tool
    {
        private readonly Dictionary<string, Specification> _specifications;
        private readonly SpecificationEventService? _eventService;
        private readonly Func<Specification, bool>? _lifecycleFor;
        private readonly Func<Specification, Task>? _onLedgerChanged;

        /// <param name="lifecycleFor">Whether the specification's project uses the lifecycle layer, by specification
        /// (TASK-214): only then does a feature keep a decision ledger. Null: never.</param>
        /// <param name="onLedgerChanged">Called after a ledger change is saved, so the repository's lifecycle layer follows it.</param>
        public FeatureManagementTool(Dictionary<string, Specification> specifications, SpecificationEventService? eventService = null,
            Func<Specification, bool>? lifecycleFor = null, Func<Specification, Task>? onLedgerChanged = null)
        {
            _specifications = specifications;
            _eventService = eventService;
            _lifecycleFor = lifecycleFor;
            _onLedgerChanged = onLedgerChanged;
        }

        public override string Name => "manage_feature";

        public override string Description =>
            "Manages features within specifications: create, update (only if status is Draft), or list features. " +
            "Features are created as 'Draft' and must be marked as 'Ready' using process_features before Wyvern will process them. " +
            "On a project with the lifecycle layer, a feature keeps a decision ledger: 'add_decision' records a choice the interview " +
            "raised as proposed, with your recommendation; 'decide' records the person's verdict on it (approved, deferred, changed " +
            "or removed) with their reason. Only approved and changed decisions are built, and a feature with decisions but none " +
            "approved waits. Never decide for the person.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    description = "Action to perform: 'create', 'update', 'list', 'add_decision' or 'decide'",
                    @enum = new[] { "create", "update", "list", "add_decision", "decide" }
                },
                specification_name = new
                {
                    type = "string",
                    description = "Name of the specification (required for all actions)"
                },
                feature_name = new
                {
                    type = "string",
                    description = "Feature name (required for create and update)"
                },
                description = new
                {
                    type = "string",
                    description = "Feature description (required for create, optional for update)"
                },
                priority = new
                {
                    type = "string",
                    description = "Feature priority: low, medium, high, critical (optional, default: medium)"
                },
                decision = new
                {
                    type = "string",
                    description = "add_decision: the choice, in one plain sentence (e.g. 'Customers can pay by card')"
                },
                recommendation = new
                {
                    type = "string",
                    description = "add_decision: your recommended verdict and why, in one line (e.g. 'approve: customers expect it')"
                },
                decision_id = new
                {
                    type = "string",
                    description = "decide: the decision's id within the feature (D1, D2, ...)"
                },
                state = new
                {
                    type = "string",
                    description = "decide: the person's verdict",
                    @enum = new[] { "approved", "deferred", "changed", "removed" }
                },
                reason = new
                {
                    type = "string",
                    description = "decide: why, in the person's words (required)"
                },
                new_text = new
                {
                    type = "string",
                    description = "decide with 'changed': the decision's new form"
                }
            },
            required = new[] { "action", "specification_name" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input, CancellationToken cancellationToken = default)
        {
            // Nothing here takes a cancellation token: SpecificationService, the event service and the ledger callback take no token
            if (!input.TryGetValue("action", out var actionObj) || !input.TryGetValue("specification_name", out var specNameObj))
            {
                return "Error: action and specification_name are required";
            }

            var action = actionObj.ToString()?.ToLower();
            var specName = specNameObj.ToString() ?? "";

            if (!_specifications.TryGetValue(specName, out var spec))
            {
                return $"Error: Specification '{specName}' not found. Load or create it first.";
            }

            // On what is on disk now, alone on the project: the session's copy may be older than a REST edit, another
            // session's change or a definition written from an answer (TASK-244)
            return await SpecificationService.EditAsync(spec, async () =>
            {
                switch (action)
                {
                    case "create":
                        return await CreateFeatureAsync(spec, input);
                    case "update":
                        return await UpdateFeatureAsync(spec, input);
                    case "list":
                        return ListFeatures(spec);
                    case "add_decision":
                    case "decide":
                        if (_lifecycleFor?.Invoke(spec) != true)
                            return $"Error: '{specName}' does not use the lifecycle layer, so its features are built whole and keep no decision ledger.";
                        return action == "add_decision" ? await AddDecisionAsync(spec, input) : await DecideAsync(spec, input);
                    default:
                        return $"Error: Unknown action '{action}'";
                }
            });
        }

        private async Task<string> CreateFeatureAsync(Specification spec, Dictionary<string, object> input)
        {
            if (!input.TryGetValue("feature_name", out var nameObj) || !input.TryGetValue("description", out var descObj))
            {
                return "Error: feature_name and description are required for create action";
            }

            var name = nameObj.ToString() ?? "";
            var description = descObj.ToString() ?? "";
            var priority = input.TryGetValue("priority", out var prioObj) ? prioObj.ToString() ?? "medium" : "medium";

            var feature = new Feature
            {
                Name = name,
                Description = description,
                Priority = priority
            };
            try
            {
                if (await SpecificationService.AddFeatureAsync(spec, feature, _eventService) is { } problem)
                    return $"Error: the feature was not created: {problem}";
            }
            catch (Exception ex)
            {
                return $"Error: feature '{name}' was not created, it could not be saved: {ex.Message}";
            }

            SendMessage("success", $"Feature created: {name}");
            return $"✅ Feature '{name}' created with status 'Draft'\nID: {feature.Id}\nPriority: {priority}\n\n" +
                   $"**⚠️ Next Step:** Use `process_features` to mark this feature as 'Ready' when you want it to be processed. " +
                   $"Only 'Ready' features will be included when you update the specification.";
        }

        private async Task<string> UpdateFeatureAsync(Specification spec, Dictionary<string, object> input)
        {
            if (!input.TryGetValue("feature_name", out var nameObj))
            {
                return "Error: feature_name is required for update action";
            }

            var name = nameObj.ToString() ?? "";

            string? result = null;
            string? featureId = null;
            string? prevDesc = null;
            string? prevPriority = null;
            string? newDesc = null;
            string? newPriority = null;

            spec.WithFeatures(features =>
            {
                var feature = features.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

                if (feature == null)
                {
                    result = $"Error: Feature '{name}' not found in specification '{spec.Name}'";
                    return;
                }

                // Allow updating Draft features only
                if (feature.Status != FeatureStatus.Draft)
                {
                    result = $"❌ Cannot update feature '{name}': Status is '{feature.Status}'. Only features with status 'Draft' can be updated.\n" +
                           $"Create a new feature instead if you need to add more functionality.";
                    return;
                }

                if (input.TryGetValue("description", out var given) && string.IsNullOrWhiteSpace(given.ToString()))
                {
                    result = $"Error: feature '{name}' was not updated: its description cannot be empty";
                    return;
                }

                featureId = feature.Id;
                prevDesc = feature.Description;
                prevPriority = feature.Priority;

                if (input.TryGetValue("description", out var descObj))
                {
                    feature.Description = descObj.ToString() ?? feature.Description;
                }

                if (input.TryGetValue("priority", out var prioObj))
                {
                    feature.Priority = prioObj.ToString() ?? feature.Priority;
                }

                newDesc = feature.Description;
                newPriority = feature.Priority;
                feature.UpdatedAt = DateTime.UtcNow;
                spec.UpdatedAt = DateTime.UtcNow;
            });

            if (result != null)
                return result;

            await SaveFeaturesAsync(spec);

            // Record event sourcing audit trail
            if (_eventService != null && featureId != null)
            {
                try { await _eventService.RecordFeatureModifiedAsync(await SpecificationService.EnsureIdAsync(spec, _eventService), featureId, name, newDesc, newPriority, prevDesc, prevPriority); }
                catch { /* Event recording is non-critical */ }
            }

            SendMessage("success", $"Feature updated: {name}");
            return $"✅ Feature '{name}' updated successfully";
        }

        private async Task LedgerChangedAsync(Specification spec)
        {
            if (_onLedgerChanged == null) return;
            try { await _onLedgerChanged(spec); }
            catch (Exception ex) { SendMessage("warning", $"Could not refresh the project's lifecycle layer: {ex.Message}"); }
        }

        private static string? Text(Dictionary<string, object> input, string key) =>
            input.TryGetValue(key, out var value) && value?.ToString() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

        /// <summary>Records a choice as a proposed decision on a Draft or Ready feature (TASK-214).</summary>
        private async Task<string> AddDecisionAsync(Specification spec, Dictionary<string, object> input)
        {
            var name = Text(input, "feature_name");
            var text = Text(input, "decision");
            var recommendation = Text(input, "recommendation");
            if (name == null || text == null || recommendation == null)
                return "Error: feature_name, decision and recommendation are required for add_decision";

            string? result = null;
            FeatureDecision? added = null;
            spec.WithFeatures(features =>
            {
                var feature = features.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (feature == null)
                    result = $"Error: Feature '{name}' not found in specification '{spec.Name}'";
                else if (feature.Status is not (FeatureStatus.Draft or FeatureStatus.Ready))
                    result = $"Error: Feature '{name}' is already {feature.Status}; record a new choice on a new feature.";
                else
                {
                    added = FeatureLedger.Add(feature, text, recommendation, DateTime.UtcNow);
                    feature.UpdatedAt = spec.UpdatedAt = DateTime.UtcNow;
                }
            });
            if (result != null)
                return result;

            await SaveFeaturesAsync(spec);
            await LedgerChangedAsync(spec);
            return $"✅ {added!.Id} proposed on '{name}': {added.Text}\nYour recommendation: {added.Recommendation}\n" +
                   "It is not built until the person decides it. Put it to them with your recommendation and record their verdict with 'decide'.";
        }

        /// <summary>Records the person's verdict on a decision, with their reason (TASK-214).</summary>
        private async Task<string> DecideAsync(Specification spec, Dictionary<string, object> input)
        {
            var name = Text(input, "feature_name");
            var id = Text(input, "decision_id");
            var state = Text(input, "state");
            if (name == null || id == null || state == null)
                return "Error: feature_name, decision_id, state and reason are required for decide";

            string? result = null;
            string? note = null;
            spec.WithFeatures(features =>
            {
                var feature = features.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (feature == null)
                {
                    result = $"Error: Feature '{name}' not found in specification '{spec.Name}'";
                    return;
                }
                if (FeatureLedger.Decide(feature, id, state, Text(input, "reason"), DateTime.UtcNow, Text(input, "new_text")) is { } refused)
                {
                    result = $"Error: {refused}";
                    return;
                }
                feature.UpdatedAt = spec.UpdatedAt = DateTime.UtcNow;
                var decision = feature.Decisions.First(d => d.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                note = $"✅ {decision.Id} on '{feature.Name}' is {decision.State.ToString().ToLowerInvariant()}: {decision.Text} ({decision.Reason})";
                if (decision.State is FeatureDecisionState.Approved or FeatureDecisionState.Changed
                    && feature.Status is not (FeatureStatus.Draft or FeatureStatus.Ready))
                    note += $"\n⚠️ '{feature.Name}' is already {feature.Status}, so this is not planned now; create a new feature to build it.";
            });
            if (result != null)
                return result;

            await SaveFeaturesAsync(spec);
            await LedgerChangedAsync(spec);
            SendMessage("success", note!);
            return note!;
        }

        private string ListFeatures(Specification spec)
        {
            var features = spec.GetFeaturesCopy();

            if (features.Count == 0)
            {
                return $"No features in '{spec.Name}'";
            }

            var result = new System.Text.StringBuilder();
            result.AppendLine($"**{features.Count} feature(s) in '{spec.Name}':**\n");
            result.AppendLine("| Status | Priority | Feature | Description |");
            result.AppendLine("|--------|----------|---------|-------------|");

            foreach (var feature in features.OrderBy(f => f.Status).ThenBy(f => SpecificationService.PriorityRank(f.Priority)))
            {
                var displayStatus = feature.Status;

                var statusIcon = displayStatus switch
                {
                    Models.Tasks.FeatureStatus.Draft => "📝",
                    Models.Tasks.FeatureStatus.Ready => "✅",
                    Models.Tasks.FeatureStatus.AssignedToWyvern => "📋",
                    Models.Tasks.FeatureStatus.InProgress => "🔨",
                    Models.Tasks.FeatureStatus.Completed => "🎉",
                    _ => "❓"
                };
                var desc = feature.Description.Length > 50 ? feature.Description[..47] + "..." : feature.Description;
                result.AppendLine($"| {statusIcon} {displayStatus} | {feature.Priority} | {feature.Name} | {desc} |");
            }

            // Each ledger, so the person sees what is proposed and what they decided (TASK-214)
            foreach (var feature in features.Where(f => f.Decisions.Count > 0))
            {
                result.AppendLine($"\n**{feature.Name}: decisions**");
                foreach (var d in feature.Decisions)
                {
                    var why = d.State == FeatureDecisionState.Proposed
                        ? (d.Recommendation is { } r ? $" (recommended: {r})" : "")
                        : (d.Reason is { } reason ? $" ({reason})" : "");
                    result.AppendLine($"- {d.Id} [{d.State.ToString().ToLowerInvariant()}] {d.Text}{why}");
                }
            }

            return result.ToString();
        }

        /// <summary>
        /// Persists the features sidecar via the canonical <see cref="SpecificationService"/>, surfacing
        /// any I/O failure as a non-critical warning (preserving the prior copy-pasted behavior).
        /// </summary>
        private async Task SaveFeaturesAsync(Specification spec)
        {
            if (string.IsNullOrEmpty(spec.Name))
                return;
            try { await SpecificationService.PersistFeaturesAsync(spec); }
            catch (Exception ex) { SendMessage("warning", $"Could not save features: {ex.Message}"); }
        }
    }
}
