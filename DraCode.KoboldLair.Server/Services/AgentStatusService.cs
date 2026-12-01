using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// What is running in each project, its Drakes and its active Kobolds (TASK-046): one producer for Warden's
    /// <c>agent_status</c> tool and <c>GET /api/v1/agents/active</c>.
    /// </summary>
    public sealed class AgentStatusService
    {
        private readonly KoboldFactory? _kobolds;
        private readonly DrakeFactory? _drakes;

        public AgentStatusService(KoboldFactory? kobolds, DrakeFactory? drakes)
        {
            _kobolds = kobolds;
            _drakes = drakes;
        }

        /// <summary>The given projects that have a Drake or an active Kobold, each with what is running.</summary>
        public List<RunningAgentInfo> Running(IEnumerable<Project> projects) =>
            projects.Select(For).Where(info => info.ActiveDrakes > 0 || info.ActiveKobolds > 0).ToList();

        /// <summary>What is running in one project (empty lists when nothing is).</summary>
        public RunningAgentInfo For(Project project)
        {
            var info = new RunningAgentInfo
            {
                ProjectId = project.Id,
                ProjectName = project.Name,
                ProjectStatus = project.Status.ToString()
            };

            if (_kobolds != null)
            {
                var projectKobolds = _kobolds.GetAllKobolds()
                    .Where(k => k.ProjectId == project.Id)
                    .ToList();

                info.ActiveKobolds = projectKobolds.Count(k =>
                    k.Status == KoboldStatus.Assigned || k.Status == KoboldStatus.Working);
                info.WorkingKobolds = projectKobolds.Count(k => k.Status == KoboldStatus.Working);
                info.AssignedKobolds = projectKobolds.Count(k => k.Status == KoboldStatus.Assigned);

                info.Kobolds = projectKobolds
                    .Where(k => k.Status == KoboldStatus.Assigned || k.Status == KoboldStatus.Working)
                    .Select(k => new KoboldInfo
                    {
                        Id = k.Id.ToString(),
                        AgentType = k.AgentType,
                        Status = k.Status.ToString(),
                        TaskDescription = k.TaskDescription,
                        StartedAt = k.StartedAt,
                        WorkingDuration = k.StartedAt.HasValue ? DateTime.UtcNow - k.StartedAt.Value : null,
                        IsStuck = k.IsStuck
                    })
                    .ToList();
            }

            if (_drakes != null)
            {
                var projectDrakes = _drakes.GetAllDrakes()
                    .Where(d => d.ProjectId == project.Id)
                    .ToList();

                info.ActiveDrakes = projectDrakes.Count;

                info.Drakes = projectDrakes.Select(d =>
                {
                    var stats = d.GetStatistics();
                    return new DrakeInfo
                    {
                        Name = d.Name,
                        TaskFile = d.TaskFilePath,
                        TotalTasks = stats.TotalTasks,
                        CompletedTasks = stats.DoneTasks,
                        WorkingTasks = stats.WorkingTasks,
                        PendingTasks = stats.UnassignedTasks
                    };
                }).ToList();
            }

            return info;
        }
    }
}
