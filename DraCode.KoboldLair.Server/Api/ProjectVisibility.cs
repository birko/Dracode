using Birko.Security.AspNetCore;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Server.Auth;

namespace DraCode.KoboldLair.Server.Api;

/// <summary>
/// Which projects a listing that spans projects (notifications, needs-you, stats) shows the caller. Who may open one
/// resource is Birko's <c>user.CanAccess(owner, view_all)</c> (TASK-139); owners are the caller's raw subject.
/// </summary>
public static class ProjectVisibility
{
    /// <summary>
    /// Whether the caller may change what is kept for a project they see (TASK-370): its owner, or one who manages projects.
    /// Seeing every project is not enough.
    /// </summary>
    public static bool MayChange(ICurrentUser user, Project project) =>
        user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ManageProjects);

    /// <summary>
    /// The caller's projects; every project for an admin asking with <c>scope=all</c> (or with no identity).
    /// </summary>
    public static IEnumerable<Project> VisibleProjects(ICurrentUser user, IProjectRepository repo, string? scope)
    {
        var admin = user.SeesEverything(KoboldLairPermissionChecker.ViewAll);
        var caller = user.Subject;
        return (admin && (scope == "all" || caller is null)) ? repo.GetAll() : repo.GetAllForOwner(caller ?? string.Empty);
    }
}
