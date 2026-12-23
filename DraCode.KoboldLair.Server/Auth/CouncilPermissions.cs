using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Server.Auth;

/// <summary>
/// The permission each of Dragon's council tools needs (TASK-361): the one the same change takes over REST or
/// <c>/wyvern</c>. Reading needs none beyond the session, which reaches only the caller's projects (TASK-360).
/// </summary>
public static class CouncilPermissions
{
    /// <summary>The permission <paramref name="tool"/> needs for <paramref name="action"/>; null when it only reads.</summary>
    public static string? NeededFor(string tool, string? action) => !TurnReceipt.IsChange(tool, action) ? null : tool switch
    {
        "retry_analysis" or "retry_failed_task" or "retry_verification" or "cancel_task" or "batch_task_operations"
            or "pending_decisions" => KoboldLairPermissionChecker.ExecuteAgents,
        "user_settings" => KoboldLairPermissionChecker.ManageConfig,
        "view_notifications" => KoboldLairPermissionChecker.ViewOwn, // marking one read
        _ => KoboldLairPermissionChecker.ManageProjects // a tool nobody listed that changes something is no exception
    };

    /// <summary>Why a caller without <paramref name="permission"/> is refused, for the person to read.</summary>
    public static string Refusal(string permission) => $"this needs the '{permission}' permission, which this user does not have.";
}
