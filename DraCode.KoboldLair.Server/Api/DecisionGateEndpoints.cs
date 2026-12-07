using System.Text.Json;
using Birko.Security.AspNetCore;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Server.Auth;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Server.Api;

/// <summary>
/// A project's decision gate (TASK-023, FEATURE-029): <c>GET</c> shows its overrides, the server default and the policy
/// in force; <c>PATCH</c> leaves a knob absent from the body as it is, clears one sent as <c>null</c> (it inherits the
/// server default again) and sets one with a value. Owner-scoped like the lifecycle switch.
/// </summary>
public static class DecisionGateEndpoints
{
    private static readonly string[] Knobs =
        ["personDecidesFromPriority", "personDecidesBelowConfidence", "allowAskHuman", "maxQuestionsPerTask", "decisionTimeoutMinutes",
         "planRevisionApproval", "taskRefinementApproval"];

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/projects/{id}/decision-gate", (string id, ICurrentUser user, ProjectService projects,
                IOptions<KoboldLairConfiguration> config) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                return Results.Ok(View(project, config.Value.DecisionGate));
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        api.MapPatch("/projects/{id}/decision-gate", async (string id, HttpRequest request, ICurrentUser user,
                ProjectService projects, IOptions<KoboldLairConfiguration> config) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();

                JsonElement body;
                try
                {
                    body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, cancellationToken: request.HttpContext.RequestAborted);
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "the body is not JSON" });
                }

                var overrides = Copy(project.DecisionGate);
                if (Apply(overrides, body) is { } error)
                    return Results.BadRequest(new { error });
                if (!await projects.SetDecisionGateAsync(project.Id, overrides))
                    return Results.NotFound();
                return Results.Ok(View(projects.GetProject(project.Id)!, config.Value.DecisionGate));
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);
    }

    /// <summary>The overrides, the server default and the policy in force, as the Settings tab shows them.</summary>
    internal static object View(Project project, DecisionGatePolicy serverDefault) => new
    {
        projectId = project.Id,
        overrides = Knobs_(project.DecisionGate ?? new DecisionGatePolicy()),
        serverDefault = Knobs_(serverDefault),
        effective = Knobs_(DecisionGatePolicy.Effective(project.DecisionGate, serverDefault)),
    };

    private static object Knobs_(DecisionGatePolicy p) => new
    {
        personDecidesFromPriority = p.PersonDecidesFromPriority?.ToString(),
        personDecidesBelowConfidence = p.PersonDecidesBelowConfidence,
        allowAskHuman = p.AllowAskHuman,
        maxQuestionsPerTask = p.MaxQuestionsPerTask,
        decisionTimeoutMinutes = p.DecisionTimeoutMinutes,
        planRevisionApproval = p.PlanRevisionApproval,
        taskRefinementApproval = p.TaskRefinementApproval,
    };

    private static DecisionGatePolicy Copy(DecisionGatePolicy? p) => new()
    {
        PersonDecidesFromPriority = p?.PersonDecidesFromPriority,
        PersonDecidesBelowConfidence = p?.PersonDecidesBelowConfidence,
        AllowAskHuman = p?.AllowAskHuman,
        MaxQuestionsPerTask = p?.MaxQuestionsPerTask,
        DecisionTimeoutMinutes = p?.DecisionTimeoutMinutes,
    };

    /// <summary>
    /// Applies a PATCH body to <paramref name="policy"/>: a knob absent stays, null clears it, a value sets it. Returns
    /// what is wrong, or null; on an error nothing should be stored.
    /// </summary>
    internal static string? Apply(DecisionGatePolicy policy, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return "the body must be an object of knobs";
        foreach (var property in body.EnumerateObject())
        {
            var name = Knobs.FirstOrDefault(k => string.Equals(k, property.Name, StringComparison.OrdinalIgnoreCase));
            if (name == null)
                return $"unknown knob '{property.Name}'; the knobs are {string.Join(", ", Knobs)}";
            var value = property.Value;
            var clear = value.ValueKind == JsonValueKind.Null;
            switch (name)
            {
                case "personDecidesFromPriority":
                    if (clear) { policy.PersonDecidesFromPriority = null; break; }
                    if (value.ValueKind != JsonValueKind.String || !Enum.TryParse<GatePriority>(value.GetString(), ignoreCase: true, out var priority)
                        || !Enum.IsDefined(priority))
                        return "personDecidesFromPriority is one of Off, Low, Normal, High, Critical";
                    policy.PersonDecidesFromPriority = priority;
                    break;
                case "personDecidesBelowConfidence":
                    if (clear) { policy.PersonDecidesBelowConfidence = null; break; }
                    if (!value.TryGetInt32(out var confidence) || confidence is < 0 or > 100)
                        return "personDecidesBelowConfidence is a percentage from 0 (off) to 100";
                    policy.PersonDecidesBelowConfidence = confidence;
                    break;
                case "allowAskHuman":
                    if (clear) { policy.AllowAskHuman = null; break; }
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return "allowAskHuman is true or false";
                    policy.AllowAskHuman = value.GetBoolean();
                    break;
                case "maxQuestionsPerTask":
                    if (clear) { policy.MaxQuestionsPerTask = null; break; }
                    if (!value.TryGetInt32(out var cap) || cap < 0)
                        return "maxQuestionsPerTask is a whole number, 0 for no cap";
                    policy.MaxQuestionsPerTask = cap;
                    break;
                case "decisionTimeoutMinutes":
                    if (clear) { policy.DecisionTimeoutMinutes = null; break; }
                    if (!value.TryGetInt32(out var minutes) || minutes < 0)
                        return "decisionTimeoutMinutes is a whole number of minutes, 0 to wait until answered";
                    policy.DecisionTimeoutMinutes = minutes;
                    break;
                case "planRevisionApproval":
                    if (clear) { policy.PlanRevisionApproval = null; break; }
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return "planRevisionApproval is true or false";
                    policy.PlanRevisionApproval = value.GetBoolean();
                    break;
                case "taskRefinementApproval":
                    if (clear) { policy.TaskRefinementApproval = null; break; }
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return "taskRefinementApproval is true or false";
                    policy.TaskRefinementApproval = value.GetBoolean();
                    break;
            }
        }
        return null;
    }
}
