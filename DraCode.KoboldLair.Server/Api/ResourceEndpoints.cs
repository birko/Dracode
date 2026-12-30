using Birko.AI.Orchestration.Models;
using Birko.Security.AspNetCore;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Auth;
using DraCode.KoboldLair.Services;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Server.Api;

/// <summary>
/// The CRUD bulk of the <c>/api/v1</c> facade (TASK-043): projects, specification, features, tasks and
/// plans — thin minimal-API handlers over the <b>same services the Dragon council tools call</b>
/// (<see cref="ProjectService"/>, <see cref="IProjectRepository"/>, <see cref="ITaskRepository"/>,
/// <see cref="KoboldPlanService"/>, <see cref="SpecificationService"/>), so there is no duplicated logic.
/// Per-caller scoping goes through the owner-or-admin rule (<c>user.CanAccess</c>) (404-not-403). Hung off the authed
/// <c>/api/v1</c> group from <see cref="ApiV1Endpoints.MapApiV1"/>.
/// </summary>
public static class ResourceEndpoints
{
    public static RouteGroupBuilder MapResourceEndpoints(this RouteGroupBuilder api)
    {
        MapProjectEndpoints(api);
        MapTaskEndpoints(api);
        MapPlanEndpoints(api);
        return api;
    }

    // ---- Projects -------------------------------------------------------

    private static void MapProjectEndpoints(RouteGroupBuilder api)
    {
        // GET /projects — owner-scoped; admins may pass ?scope=all to see every project. Each project carries its
        // task counts for the homepage's progress (TASK-145); `tasks` is null when there is no task store.
        api.MapGet("/projects", async (ICurrentUser user, IProjectRepository repo, ITaskRepository? tasks, string? scope) =>
            {
                var admin = user.SeesEverything(KoboldLairPermissionChecker.ViewAll);
                var caller = user.Subject;
                var list = (admin && scope == "all")
                    ? repo.GetAll()
                    : admin && caller is null
                        ? repo.GetAll()                       // auth-off single-user → see all
                        : repo.GetAllForOwner(caller ?? string.Empty);
                var views = new List<object>();
                foreach (var project in list)
                    views.Add(ProjectListView(project, tasks is null ? null : await tasks.GetByProjectAsync(project.Id)));
                return Results.Ok(views);
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        // POST /projects — create a project owned by the caller; optional initial specification content.
        api.MapPost("/projects", async (CreateProjectDto dto, ICurrentUser user,
                ProjectService projects, IProjectRepository repo, SpecificationService specs) =>
            {
                if (string.IsNullOrWhiteSpace(dto.Name))
                    return Results.BadRequest(new { error = "name is required" });
                if (SpecificationService.NameProblem(dto.Name) is { } nameProblem)
                    return Results.BadRequest(new { error = nameProblem });

                // Validate everything BEFORE any file write, so a rejected request never orphans a
                // project folder / specification.md on disk.
                var owner = user.Subject;
                if (string.IsNullOrWhiteSpace(owner))
                    // RegisterProject requires a real owner sub (FEATURE-019 D8); a subject-less caller gets a clean 400, not a 500 + orphaned files.
                    return Results.BadRequest(new { error = "an authenticated caller identity (sub) is required to create a project" });
                // The project folder is name-derived, so names are unique. Refuse a collision with 409 —
                // otherwise SaveContentAsync would overwrite another owner's specification.md and
                // RegisterProject would hand back their project (cross-tenant write + leak).
                if (repo.GetByName(dto.Name) is not null)
                    return Results.Conflict(new { error = $"a project named '{dto.Name}' already exists" });

                await projects.CreateProjectFolderAsync(dto.Name);
                var spec = await specs.SaveContentAsync(dto.Name, dto.SpecificationContent ?? string.Empty);
                var project = projects.RegisterProject(dto.Name, spec.FilePath, owner, dto.LifecycleEnabled ?? true);
                await projects.RefreshLifecycleLayerAsync(project); // a switched-on project starts with the layer (TASK-213)
                return Results.Created($"/api/v1/projects/{project.Id}", ProjectView(project));
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        // GET /projects/{id}
        api.MapGet("/projects/{id}", (string id, ICurrentUser user, ProjectService projects) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                return Results.Ok(ProjectView(project));
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        // DELETE /projects/{id} — a cancelled project only, with its folder (TASK-074); the same path as Keeper's
        // delete_project. Any other execution state is 409: cancel it first (PATCH /projects/{id}/execution).
        api.MapDelete("/projects/{id}", async (string id, ICurrentUser user, ProjectService projects) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                var result = await projects.DeleteProjectAsync(project.Id, deleteFiles: true);
                return result.Outcome switch
                {
                    ProjectDeletionOutcome.Deleted => Results.NoContent(),
                    ProjectDeletionOutcome.NotCancelled => Results.Conflict(new { error = $"Cannot delete '{project.Name}': {result.Message}." }),
                    _ => Results.NotFound()
                };
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        // PATCH /projects/{id}/execution { state } — Running, Paused, Suspended or Cancelled (TASK-074), as Warden's
        // pause/resume/suspend/cancel tools set it. Cancelled is final: leaving it is 409.
        api.MapPatch("/projects/{id}/execution", (string id, ExecutionStateDto dto, ICurrentUser user, ProjectService projects) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                if (!Enum.TryParse<ProjectExecutionState>(dto.State, ignoreCase: true, out var state)
                    || !Enum.IsDefined(state) || int.TryParse(dto.State, out _))
                    return Results.BadRequest(new { error = "state must be Running, Paused, Suspended or Cancelled" });
                if (!projects.SetExecutionState(project.Id, state))
                    return Results.Conflict(new { error = $"'{project.Name}' cannot go from {project.ExecutionState} to {state}." });
                return Results.Ok(ProjectView(projects.GetProject(project.Id)!));
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        // GET/PUT /projects/{id}/specification
        api.MapGet("/projects/{id}/specification", async (string id, ICurrentUser user,
                ProjectService projects, SpecificationService specs) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                var spec = await specs.LoadByNameAsync(project.Name);
                return spec is null
                    ? Results.Ok(new { project.Name, content = "", version = 0 })
                    : Results.Ok(new { spec.Name, spec.Content, spec.Version, spec.ContentHash });
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        api.MapPut("/projects/{id}/specification", async (string id, UpdateSpecDto dto, ICurrentUser user,
                ProjectService projects, SpecificationService specs) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                if (dto.Content is null)
                    return Results.BadRequest(new { error = "content is required" });
                var spec = await specs.SaveContentAsync(project.Name, dto.Content);
                // Re-analysed like a change Dragon makes, and on a layer-on project Wyrm's records refreshed first (TASK-240)
                projects.MarkSpecificationModified(project.Paths.Specification);
                return Results.Ok(new { spec.Name, spec.Version, spec.ContentHash });
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        // PATCH /projects/{id}/agents/{type} — switch one pipeline agent on or off for the project (a Drake
        // switched off leaves the project to /kobold project mode).
        api.MapPatch("/projects/{id}/agents/{type}", async (string id, string type, SetAgentEnabledDto dto,
                ICurrentUser user, ProjectService projects) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                var agentType = type.ToLowerInvariant();
                if (!AgentConfigurationTool.IsValidAgentType(agentType))
                    return Results.BadRequest(new { error = "type must be one of: wyvern, wyrm, drake, kobold" });
                if (dto.Enabled is null)
                    return Results.BadRequest(new { error = "enabled is required" });
                await projects.SetAgentEnabledAsync(project.Id, agentType, dto.Enabled.Value);
                return Results.Ok(new { projectId = project.Id, agentType, enabled = dto.Enabled.Value });
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        // PATCH /projects/{id}/lifecycle — switch the project's lifecycle layer on or off (TASK-211, FEATURE-078 D5), and/or
        // whether KoboldLair commits its lifecycle files (TASK-213)
        api.MapPatch("/projects/{id}/lifecycle", async (string id, SetLifecycleDto dto, ICurrentUser user, ProjectService projects) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                if (dto.Enabled is null && dto.Commit is null)
                    return Results.BadRequest(new { error = "enabled or commit is required" });
                if (dto.Commit is { } commit && !await projects.SetLifecycleCommitsAsync(project.Id, commit))
                    return Results.NotFound();
                if (dto.Enabled is { } enabled && !await projects.SetLifecycleEnabledAsync(project.Id, enabled))
                    return Results.NotFound();
                var updated = projects.GetProject(project.Id)!;
                return Results.Ok(new { projectId = project.Id, lifecycleEnabled = updated.LifecycleEnabled, lifecycleCommits = updated.LifecycleCommits });
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        // GET/POST/DELETE /projects/{id}/preview, POST …/preview/keep — the project's public preview (TASK-143, FEATURE-026
        // D23): its state, publish a workspace folder (the last one, else the suggestion), unpublish, and keep (the
        // reminder). Owner-scoped; 409 while previews are not set up on this server, 422 for a refused folder.
        api.MapGet("/projects/{id}/preview", (string id, ICurrentUser user, ProjectService projects, PreviewService previews) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                return Results.Ok(PreviewView(project, previews));
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        api.MapPost("/projects/{id}/preview", async (string id, PublishPreviewDto? dto, ICurrentUser user, ProjectService projects,
                PreviewService previews) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                var result = await previews.PublishAsync(project.Id, string.IsNullOrWhiteSpace(dto?.Folder) ? null : dto.Folder);
                return result.Outcome switch
                {
                    PreviewOutcome.Published => Results.Ok(new
                    {
                        url = result.Url,
                        message = result.Message,
                        skipped = result.Skipped,
                        preview = PreviewView(projects.GetProject(project.Id)!, previews),
                    }),
                    PreviewOutcome.NotConfigured => Results.Conflict(new { error = result.Message }),
                    PreviewOutcome.NotFound => Results.NotFound(),
                    _ => Results.UnprocessableEntity(new { error = result.Message }),
                };
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        api.MapDelete("/projects/{id}/preview", async (string id, ICurrentUser user, ProjectService projects, PreviewService previews) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                return await previews.UnpublishAsync(project.Id) ? Results.NoContent() : Results.NotFound();
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        api.MapPost("/projects/{id}/preview/keep", async (string id, ICurrentUser user, ProjectService projects, PreviewService previews) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                return await previews.KeepAsync(project.Id)
                    ? Results.Ok(PreviewView(projects.GetProject(project.Id)!, previews))
                    : Results.NotFound();
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        // GET/POST /projects/{id}/features, DELETE …/features/{featureId}
        api.MapGet("/projects/{id}/features", async (string id, ICurrentUser user,
                ProjectService projects, SpecificationService specs) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                var spec = await specs.LoadByNameAsync(project.Name);
                return Results.Ok((spec?.Features ?? new List<Feature>()).Select(FeatureView));
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        api.MapPost("/projects/{id}/features", async (string id, CreateFeatureDto dto, ICurrentUser user,
                ProjectService projects, SpecificationService specs) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Description))
                    return Results.BadRequest(new { error = "name and description are required" });

                // Loaded, changed and saved alone on the project, so a concurrent edit is not lost (TASK-075)
                return await specs.WithSpecificationAsync(project.Name, async spec =>
                {
                    if (spec is null)
                        return Results.NotFound();

                    var feature = new Feature
                    {
                        Name = dto.Name,
                        Description = dto.Description,
                        Priority = dto.Priority ?? "medium"
                    };
                    if (await SpecificationService.AddFeatureAsync(spec, feature, specs.EventService) is { } problem)
                        return Results.BadRequest(new { error = problem });
                    return Results.Created($"/api/v1/projects/{id}/features/{feature.Id}", FeatureView(feature));
                });
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        // POST /projects/{id}/features/{featureId}/ready — only Ready features are planned and built (TASK-381). The project
        // is analysed for it; the reply's `analysis` says when, or why not
        api.MapPost("/projects/{id}/features/{featureId}/ready", async (string id, string featureId,
                ICurrentUser user, ProjectService projects, SpecificationService specs) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                return await specs.WithSpecificationAsync(project.Name, async spec =>
                {
                    if (spec?.Features.FirstOrDefault(f => f.Id == featureId) is not { } feature)
                        return Results.NotFound();
                    if (!SpecificationService.TryMarkReady(feature))
                        return Results.Conflict(new { error = $"'{feature.Name}' is {feature.Status}: only a Draft feature can be marked Ready" });
                    await SpecificationService.PersistFeaturesAsync(spec);
                    return Results.Ok(new { feature = FeatureView(feature), analysis = projects.MarkSpecificationModified(project.Paths.Specification) });
                });
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        api.MapDelete("/projects/{id}/features/{featureId}", async (string id, string featureId,
                ICurrentUser user, ProjectService projects, SpecificationService specs) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                return await specs.WithSpecificationAsync(project.Name, async spec =>
                {
                    if (spec is null)
                        return Results.NotFound();

                    // The rule and the history of Dragon's delete_feature (TASK-386)
                    var (feature, removed) = await SpecificationService.RemoveFeatureAsync(spec, f => f.Id == featureId,
                        "Deleted over REST", specs.EventService);
                    if (feature is null)
                        return Results.NotFound();
                    if (!removed)
                        return Results.Conflict(new { error = $"'{feature.Name}' is {feature.Status}: only a Draft feature can be deleted" });
                    return Results.NoContent();
                });
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);
    }

    // ---- Tasks ----------------------------------------------------------

    private static void MapTaskEndpoints(RouteGroupBuilder api)
    {
        // GET /projects/{id}/tasks
        api.MapGet("/projects/{id}/tasks", async (string id, ICurrentUser user,
                ProjectService projects, ITaskRepository? tasks) =>
            {
                if (tasks is null) return TaskStoreUnavailable();
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                var list = await tasks.GetByProjectAsync(id);
                return Results.Ok(list.Select(t => TaskView(t, list)));
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        // GET /tasks/{id}
        api.MapGet("/tasks/{id}", async (string id, ICurrentUser user,
                ProjectService projects, ITaskRepository? tasks) =>
            {
                if (tasks is null) return TaskStoreUnavailable();
                var task = await tasks.GetByIdAsync(id);
                if (task is null || !CanAccessTask(user, projects, task))
                    return Results.NotFound();
                var siblings = task.ProjectId is { } projectId ? await tasks.GetByProjectAsync(projectId) : null;
                return Results.Ok(TaskView(task, siblings));
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        // POST /tasks/{id}/retry — reset a failed task so the Drake picks it up again.
        // Through Drake (TASK-153): its tracker and task file are what it works from, so a reset of the store row
        // alone left the task Failed.
        api.MapPost("/tasks/{id}/retry", async (string id, ICurrentUser user,
                ProjectService projects, DrakeFactory drakes, ITaskRepository? tasks) =>
            {
                if (tasks is null) return TaskStoreUnavailable();
                var task = await tasks.GetByIdAsync(id);
                if (task is null || !CanAccessTask(user, projects, task))
                    return Results.NotFound();
                var project = projects.GetProject(task.ProjectId);
                if (project is null)
                    return Results.NotFound();
                var retry = await drakes.RetryFailedTaskAsync(project, id);
                var (outcome, status) = retry;
                return outcome switch
                {
                    // projectReopenedFrom: the finished status the project was put back to InProgress from (TASK-196)
                    TaskRetryOutcome.Retried => Results.Ok(new
                    {
                        id, status = TaskStatus.Unassigned.ToString(), projectReopenedFrom = retry.ReopenedFrom?.ToString()
                    }),
                    TaskRetryOutcome.NotFailed => Results.BadRequest(new { error = $"task is {status}; only Failed tasks can be retried" }),
                    _ => Results.NotFound()
                };
            })
            .RequirePermission(KoboldLairPermissionChecker.ExecuteAgents);

        // POST /tasks/{id}/cancel — won't do (TASK-210, FEATURE-078 D1). Through Drake, like retry: never picked up again;
        // a done task, or one waiting on a person's decision, is refused.
        api.MapPost("/tasks/{id}/cancel", async (string id, CancelTaskDto? dto, ICurrentUser user,
                ProjectService projects, DrakeFactory drakes, ITaskRepository? tasks) =>
            {
                if (tasks is null) return TaskStoreUnavailable();
                var task = await tasks.GetByIdAsync(id);
                if (task is null || !CanAccessTask(user, projects, task))
                    return Results.NotFound();
                var project = projects.GetProject(task.ProjectId);
                if (project is null)
                    return Results.NotFound();
                var cancel = await drakes.CancelTaskAsync(project, id, dto?.Reason);
                return cancel.Outcome switch
                {
                    TaskCancelOutcome.Cancelled => Results.Ok(new { id, status = TaskStatus.Cancelled.ToString(), state = TaskLifecycle.CancelledState }),
                    TaskCancelOutcome.NotCancellable => Results.BadRequest(new
                    {
                        error = $"task is {TaskLifecycle.State(cancel.Status!.Value)}; a done or cancelled task, or one waiting on a decision, cannot be cancelled"
                    }),
                    _ => Results.NotFound()
                };
            })
            .RequirePermission(KoboldLairPermissionChecker.ExecuteAgents);

        // POST /tasks/{id}/priority — manual priority override.
        // Through Drake (TASK-154), like retry: setting only the store row was overwritten by Drake's next save.
        api.MapPost("/tasks/{id}/priority", async (string id, SetPriorityDto dto, ICurrentUser user,
                ProjectService projects, DrakeFactory drakes, ITaskRepository? tasks) =>
            {
                if (tasks is null) return TaskStoreUnavailable();
                if (!Enum.TryParse<TaskPriority>(dto.Priority, ignoreCase: true, out var priority)
                    || !Enum.IsDefined(priority) || int.TryParse(dto.Priority, out _))
                    return Results.BadRequest(new { error = "priority must be one of: low, normal, high, critical" });
                var task = await tasks.GetByIdAsync(id);
                if (task is null || !CanAccessTask(user, projects, task))
                    return Results.NotFound();
                var project = projects.GetProject(task.ProjectId);
                if (project is null)
                    return Results.NotFound();
                var change = await drakes.SetTaskPriorityAsync(project, id, priority);
                return change.Outcome switch
                {
                    TaskPriorityOutcome.Set => Results.Ok(new { id, priority = priority.ToString() }),
                    TaskPriorityOutcome.AlreadyDone => Results.BadRequest(new { error = "task is Done; its priority can no longer change" }),
                    _ => Results.NotFound()
                };
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);
    }

    // ---- Plans ----------------------------------------------------------

    private static void MapPlanEndpoints(RouteGroupBuilder api)
    {
        // GET /projects/{id}/plans
        api.MapGet("/projects/{id}/plans", async (string id, ICurrentUser user,
                ProjectService projects, KoboldPlanService plans) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                var list = await plans.GetPlansForProjectAsync(id);
                return Results.Ok(list.Select(PlanSummary));
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        // GET /plans/{id} — {id} is the taskId (one plan per task); returns step progress.
        api.MapGet("/plans/{id}", async (string id, ICurrentUser user,
                ProjectService projects, ITaskRepository? tasks, KoboldPlanService plans) =>
            {
                if (tasks is null) return TaskStoreUnavailable();
                var task = await tasks.GetByIdAsync(id);
                if (task is null || task.ProjectId is null || !CanAccessTask(user, projects, task))
                    return Results.NotFound();
                var plan = await plans.LoadPlanAsync(task.ProjectId, id);
                return plan is null ? Results.NotFound() : Results.Ok(PlanDetail(plan));
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);
    }

    // ---- Helpers + projections -----------------------------------------

    private static IResult TaskStoreUnavailable() =>
        Results.Problem(detail: "task repository is unavailable (requires the SQLite backend)",
            statusCode: StatusCodes.Status503ServiceUnavailable);

    private static bool CanAccessTask(ICurrentUser user, ProjectService projects, TaskRecord task)
    {
        if (user.SeesEverything(KoboldLairPermissionChecker.ViewAll))
            return true;
        if (task.ProjectId is null)
            return false;
        var project = projects.GetProject(task.ProjectId);
        return project is not null && user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll);
    }

    /// <summary>A project's preview as the workspace shows it (TASK-143).</summary>
    private static object PreviewView(Project project, PreviewService previews) => new
    {
        configured = previews.IsConfigured,
        published = project.Preview != null,
        url = previews.UrlOf(project.Preview),
        name = project.Preview?.Name,
        folder = project.Preview?.SourceFolder,
        publishedAt = project.Preview?.PublishedAt,
        bytes = project.Preview?.Bytes,
        files = project.Preview?.Files,
        remindAt = project.Preview?.RemindAt,
        reminded = project.Preview is { RemindAt: null },
        suggestedFolder = project.Preview == null ? previews.SuggestFolder(project) : null,
    };

    private static object ProjectView(Project p) => new
    {
        p.Id,
        p.Name,
        ownerId = p.OwnerId,
        status = p.Status.ToString(),
        executionState = p.ExecutionState.ToString(),
        lifecycleEnabled = p.LifecycleEnabled,
        lifecycleCommits = p.LifecycleCommits,
        sandboxMode = DraCode.KoboldLair.Models.Configuration.SandboxModes.Normalize(p.Security.SandboxMode),
        // How this server bounds the project's commands (TASK-245): bubblewrap, or the clean environment only
        commandSandbox = Birko.AI.Tools.BubblewrapSandbox.IsAvailable() ? "bubblewrap" : "environment",
        createdAt = p.Timestamps.CreatedAt
    };

    /// <summary>
    /// A listed project with its task counts. In progress is a task a Kobold has taken (<c>NotInitialized</c>) or is
    /// working on; failed counts <c>Failed</c> only, not the tasks blocked behind one.
    /// </summary>
    private static object ProjectListView(Project p, List<TaskRecord>? tasks) => new
    {
        p.Id,
        p.Name,
        ownerId = p.OwnerId,
        status = p.Status.ToString(),
        executionState = p.ExecutionState.ToString(),
        lifecycleEnabled = p.LifecycleEnabled,
        createdAt = p.Timestamps.CreatedAt,
        tasks = tasks is null ? null : new
        {
            total = tasks.Count,
            done = tasks.Count(t => t.Status == TaskStatus.Done),
            inProgress = tasks.Count(t => t.Status is TaskStatus.NotInitialized or TaskStatus.Working),
            failed = tasks.Count(t => t.Status == TaskStatus.Failed)
        }
    };

    private static object FeatureView(Feature f) => new
    {
        f.Id,
        f.Name,
        f.Description,
        f.Priority,
        status = f.Status.ToString(),
        // The feature's decision ledger (TASK-214): current form, state, the person's reason or Dragon's recommendation
        decisions = f.Decisions.Select(d => new
        {
            d.Id,
            d.Text,
            state = d.State.ToString().ToLowerInvariant(),
            d.Reason,
            d.Recommendation
        })
    };

    /// <param name="siblings">The project's tasks, to see a cancelled dependency (TASK-210); null skips that.</param>
    private static object TaskView(TaskRecord t, IEnumerable<TaskRecord>? siblings = null) => new
    {
        t.Id,
        task = t.Task,
        projectId = t.ProjectId,
        status = t.Status.ToString(),
        // The lifecycle vocabulary (TASK-210, FEATURE-078 D1) and the blocked flag with its reason
        state = TaskLifecycle.State(t.Status),
        blocked = TaskLifecycle.BlockedReason(t, siblings),
        priority = t.Priority.ToString(),
        assignedAgent = t.AssignedAgent,
        featureId = t.FeatureId,
        errorMessage = t.ErrorMessage,
        commitFailed = t.CommitFailed,
        // What the finished task left for the tasks that depend on it (TASK-274)
        handoffNote = t.HandoffNote
    };

    private static object PlanSummary(KoboldImplementationPlan p) => new
    {
        taskId = p.TaskId,
        projectId = p.ProjectId,
        status = p.Status.ToString(),
        totalSteps = p.Steps.Count,
        completedSteps = p.Steps.Count(s => s.Status == StepStatus.Completed),
        createdAt = p.CreatedAt
    };

    private static object PlanDetail(KoboldImplementationPlan p) => new
    {
        taskId = p.TaskId,
        projectId = p.ProjectId,
        taskDescription = p.TaskDescription,
        status = p.Status.ToString(),
        totalSteps = p.Steps.Count,
        completedSteps = p.Steps.Count(s => s.Status == StepStatus.Completed),
        createdAt = p.CreatedAt,
        steps = p.Steps.Select(s => new
        {
            s.Index,
            s.Title,
            s.Description,
            status = s.Status.ToString()
        })
    };

    // ---- Request DTOs ---------------------------------------------------

    /// <param name="LifecycleEnabled">Whether the project uses the lifecycle layer (TASK-211); on when left out.</param>
    public sealed record CreateProjectDto(string Name, string? SpecificationContent, bool? LifecycleEnabled = null);
    /// <param name="Commit">Whether KoboldLair commits the lifecycle files it writes (TASK-213).</param>
    public sealed record SetLifecycleDto(bool? Enabled, bool? Commit = null);

    /// <summary>The folder of the workspace to publish (TASK-143); null: the one used last, else the suggested one.</summary>
    public sealed record PublishPreviewDto(string? Folder);
    public sealed record CancelTaskDto(string? Reason);
    public sealed record UpdateSpecDto(string? Content);
    public sealed record ExecutionStateDto(string? State);
    public sealed record CreateFeatureDto(string Name, string Description, string? Priority);
    public sealed record SetPriorityDto(string Priority);
    public sealed record SetAgentEnabledDto(bool? Enabled);
}
