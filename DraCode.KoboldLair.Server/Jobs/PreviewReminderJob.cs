using Birko.BackgroundJobs;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Server.Jobs
{
    /// <summary>
    /// The preview reminder (TASK-143, FEATURE-026 D23), run every hour: each preview public for 30 days since its last
    /// publish (or Keep) gets one notification on its project (the bell and Dragon), naming its address and how to keep or
    /// unpublish it. A preview never expires: ignoring the reminder changes nothing.
    /// </summary>
    public class PreviewReminderJob(PreviewService previews, ProjectNotificationService notifications, ILogger<PreviewReminderJob> logger) : IJob
    {
        public const string NotificationType = "preview_reminder";

        public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            foreach (var project in previews.TakeDueReminders())
            {
                var url = previews.UrlOf(project.Preview) ?? project.Preview?.Name ?? "";
                notifications.Notify(project.Name, NotificationType,
                    $"{project.Name}'s preview has been public for 30 days at {url}. Keep it or unpublish it from the project's " +
                    "Preview, or ask Dragon; left alone, it stays up.",
                    new Dictionary<string, string> { ["projectId"] = project.Id, ["url"] = url });
                logger.LogInformation("Reminded the owner of {Project} that its preview is still public", project.Name);
            }
            return Task.CompletedTask;
        }
    }
}
