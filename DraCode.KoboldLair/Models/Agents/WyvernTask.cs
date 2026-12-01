namespace DraCode.KoboldLair.Models.Agents
{
    public class WyvernTask
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string AgentType { get; set; } = "coding";
        public string Complexity { get; set; } = "medium";
        public List<string> Dependencies { get; set; } = new();
        public int DependencyLevel { get; set; }
        public string Priority { get; set; } = "medium";
        public string? FeatureId { get; set; }

        /// <summary>
        /// Steps a person follows to check the task by hand (TASK-238, FEATURE-078 D2): what to do and what to see, each one
        /// line. Rendered in the plan's task file; empty for an analysis made before this.
        /// </summary>
        public List<string> HumanTestPlan { get; set; } = new();
    }
}
