using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// How far each feature of a specification is, told from the tasks linked to it (<see cref="TaskRecord.FeatureId"/>) in
    /// every area of the project (TASK-351): in progress once one of its tasks was started, completed when all of them are
    /// done or cancelled and at least one is done, and in progress again when a completed one's task is reopened or added.
    /// An open fix task holds its feature back, as its work belongs in the branch; one that failed does not, since the task it
    /// fixes says whether the feature is done (TASK-371).
    /// A Draft or Ready feature is the specification's to move, and one with no task stays as it is.
    /// </summary>
    public static class FeatureProgress
    {
        /// <summary>The features whose status the tasks change, each with its new status; nothing is changed here.</summary>
        public static List<(Feature Feature, FeatureStatus Status)> Changes(IEnumerable<Feature> features, IEnumerable<TaskRecord> tasks)
        {
            var byFeature = tasks.Where(t => !string.IsNullOrEmpty(t.FeatureId) && !GivenUpFix(t)).ToLookup(t => t.FeatureId!, t => t.Status);
            var changes = new List<(Feature, FeatureStatus)>();
            foreach (var feature in features)
            {
                if (feature.Status is not (FeatureStatus.AssignedToWyvern or FeatureStatus.InProgress or FeatureStatus.Completed)
                    || Told(byFeature[feature.Id].ToList()) is not { } status)
                    continue;
                // Work never goes back to only assigned: a retried task waits again, but the feature was begun
                if (status == FeatureStatus.AssignedToWyvern && feature.Status != FeatureStatus.AssignedToWyvern)
                    status = FeatureStatus.InProgress;
                if (status != feature.Status)
                    changes.Add((feature, status));
            }
            return changes;
        }

        private static bool GivenUpFix(TaskRecord task) =>
            task.FixesTaskId != null && task.Status is TaskStatus.Failed or TaskStatus.BlockedByFailure;

        private static FeatureStatus? Told(List<TaskStatus> tasks)
        {
            if (tasks.All(t => t == TaskStatus.Cancelled)) // none at all, too
                return null;
            if (tasks.All(t => t is TaskStatus.Done or TaskStatus.Cancelled))
                return FeatureStatus.Completed;
            return tasks.Any(t => t is not (TaskStatus.Unassigned or TaskStatus.BlockedByFailure or TaskStatus.Cancelled))
                ? FeatureStatus.InProgress
                : FeatureStatus.AssignedToWyvern;
        }
    }
}
