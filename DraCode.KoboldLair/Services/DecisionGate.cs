using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// The per-project decision gate (TASK-023, FEATURE-029), behind both of Drake's policy hooks. It reads the policy in
    /// force for the project at each escalation and question, so a change applies to the next one. A person decides an
    /// escalation, of any kind, when its task is at or above the priority knob or its latest reflection is below the
    /// confidence knob. A policy that cannot be read keeps the automatic behaviour.
    /// </summary>
    public sealed class DecisionGate(Func<string, DecisionGatePolicy> policyFor)
        : IEscalationDispositionPolicy, IAskHumanPolicy, IProposalApprovalPolicy
    {
        /// <summary>Which changes answering an escalation wait for a person (TASK-255); none when the policy cannot be read.</summary>
        public ProposalApproval ApprovalFor(string projectId)
        {
            var policy = Read(projectId);
            return policy == null
                ? new ProposalApproval()
                : new ProposalApproval(policy.PlanRevisionApproval ?? false, policy.TaskRefinementApproval ?? false, policy.Timeout);
        }

        public EscalationRoute Choose(EscalationAlert alert, TaskRecord? task)
        {
            var policy = Read(task?.ProjectId ?? alert.ProjectId);
            if (policy == null)
                return new EscalationRoute(EscalationDisposition.AutoResolve);

            var byPriority = task != null && policy.PersonDecidesFor(task.Priority);
            var byConfidence = policy.PersonDecidesBelowConfidence is > 0 and var threshold
                               && alert.ReflectionHistory is { Count: > 0 } reflections
                               && reflections[^1].ConfidencePercent < threshold;

            return byPriority || byConfidence
                ? new EscalationRoute(EscalationDisposition.HumanDecisionRequired, policy.Timeout)
                : new EscalationRoute(EscalationDisposition.AutoResolve);
        }

        public AskHumanLimits For(string projectId)
        {
            var policy = Read(projectId);
            if (policy == null)
                return new AskHumanLimits();
            return new AskHumanLimits(
                Allow: policy.AllowAskHuman ?? true,
                MaxQuestionsPerTask: policy.MaxQuestionsPerTask is > 0 and var cap ? cap : null,
                Timeout: policy.Timeout);
        }

        private DecisionGatePolicy? Read(string projectId)
        {
            try
            {
                return policyFor(projectId);
            }
            catch
            {
                return null; // today's behaviour rather than a stuck escalation
            }
        }
    }
}
