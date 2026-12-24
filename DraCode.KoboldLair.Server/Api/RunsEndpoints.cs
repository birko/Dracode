using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Birko.Communication.SSE;
using Birko.Communication.SSE.AspNetCore;
using Birko.Security.AspNetCore;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Server.Auth;
using DraCode.KoboldLair.Server.Models.WebSocket;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Server.Api;

/// <summary>
/// <c>/api/v1/runs</c> REST surface (TASK-044): start a Kobold run and poll its status, reusing the same
/// <see cref="IKoboldRunModeHandler"/> dispatch as the <c>/kobold</c> WebSocket (one run engine, two
/// transports). Start is fire-and-forget — the run executes in the background and publishes to TASK-037's
/// event source; <see cref="RunRegistry"/> folds that stream into a queryable status that outlives the run.
/// Live streaming of the same run is TASK-045's SSE endpoint (it subscribes to the same <c>runId</c>).
/// </summary>
public static class RunsEndpoints
{
    /// <summary>Hangs the runs endpoints off the authed <c>/api/v1</c> group from <see cref="ApiV1Endpoints.MapApiV1"/>.</summary>
    public static RouteGroupBuilder MapRunEndpoints(this RouteGroupBuilder api)
    {
        // POST /api/v1/runs — start a run, return its id immediately (202). Body is the same permissive
        // KoboldRunRequest the WS endpoint parses; `mode` selects the handler (adhoc | project).
        api.MapPost("/runs", async (
                KoboldRunRequest request,
                ICurrentUser user,
                IEnumerable<IKoboldRunModeHandler> handlers,
                RunRegistry registry,
                HttpContext ctx) =>
            {
                if (string.IsNullOrWhiteSpace(request.Mode))
                    return Results.BadRequest(new { error = "missing 'mode' in request body" });

                var handler = handlers.FirstOrDefault(h =>
                    string.Equals(h.Mode, request.Mode, StringComparison.OrdinalIgnoreCase));
                if (handler is null)
                    return Results.BadRequest(new { error = $"unknown mode '{request.Mode}'" });

                var owner = user.Subject;
                var caller = WebSocketCaller.From(user);
                if (!handler.TargetVisible(request, caller)) // before the run is registered (TASK-346)
                    return Results.NotFound(new { error = IKoboldRunModeHandler.NotFoundMessage(request) });

                // Subscribe-before-start: register (which subscribes to the event source) before the run begins,
                // so no early/terminal events are missed (the event source has no replay).
                var runId = Guid.NewGuid();
                registry.Register(runId, owner, handler.Mode, ProjectOf(request, handler.Mode), request.TaskId, request.Prompt ?? request.Task);

                // Fire-and-forget: StartAsync kicks the run off on a background task and returns its start info.
                // A synchronous failure (bad payload, project not runnable) surfaces as 400 and fails the run.
                try
                {
                    var info = await handler.StartAsync(request, runId, caller, ctx.RequestAborted);
                    return Results.Accepted($"/api/v1/runs/{runId}",
                        new { runId, mode = info.Mode, worktree = info.Worktree });
                }
                catch (Exception ex)
                {
                    // Any synchronous start failure must fail the run (else it strands in Pending — never pruned,
                    // its event-source reader parked). Caller-input errors → 400; anything else → 500.
                    registry.Fail(runId, ex.Message);
                    return ex is ArgumentException or InvalidOperationException
                        ? Results.BadRequest(new { error = ex.Message })
                        : Results.Problem(detail: "failed to start run", statusCode: StatusCodes.Status500InternalServerError);
                }
            })
            .RequirePermission(KoboldLairPermissionChecker.ExecuteAgents);

        // GET /api/v1/runs/{id} — current status. 404 (not 403) for unknown OR not-yours, so existence
        // of another caller's run isn't leaked.
        api.MapGet("/runs/{id:guid}", (Guid id, ICurrentUser user, RunRegistry registry) =>
            {
                var run = registry.Get(id);
                if (run is null)
                    return Results.NotFound();

                // Ownership: admins see all; otherwise the caller must have a concrete identity that matches the
                // run's owner. A null caller identity or a null-owner run is never readable by a non-admin (so a
                // subject-less token can't read another subject-less caller's run). 404 (not 403) avoids leaking existence.
                var owner = user.Subject;
                if (!IsAdmin(user) && (owner is null || run.Owner is null || run.Owner != owner))
                    return Results.NotFound();

                return Results.Ok(View(run));
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        // GET /api/v1/runs — the caller's runs, newest first (TASK-155); every run for an admin asking with
        // ?scope=all. ?projectId= keeps that project's runs (404 for a project the caller cannot see), and with
        // &adhoc=true the caller's ad-hoc runs too, which belong to no project (FEATURE-026 D7).
        api.MapGet("/runs", (ICurrentUser user, RunRegistry registry, IProjectRepository projects,
                string? scope, string? projectId, bool? adhoc) =>
            {
                var caller = user.Subject;
                var runs = IsAdmin(user) && (scope == "all" || caller is null) ? registry.List() : registry.ListByOwner(caller);
                if (!IsAdmin(user) && caller is null)
                    runs = []; // a subject-less caller owns nothing it could be shown
                if (projectId != null)
                {
                    var project = projects.GetById(projectId);
                    if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                        return Results.NotFound();
                    var withAdHoc = adhoc == true;
                    runs = runs.Where(r => r.ProjectId == projectId || (withAdHoc && r.ProjectId is null && r.Owner == caller)).ToList();
                }
                return Results.Ok(runs.Select(View));
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        // GET /api/v1/runs/{id}/events — the run's events as a text/event-stream, from now until the run ends
        // (TASK-045). Same frames as the /kobold WebSocket: `event:` is the frame type, `data:` its JSON. Browsers
        // authenticate with ?token= (EventSource cannot set headers). Same ownership rule as GET /runs/{id}.
        api.MapGet("/runs/{id:guid}/events", (Guid id, ICurrentUser user, RunRegistry registry, RunEvents events) =>
            {
                var run = registry.Get(id);
                var owner = user.Subject;
                if (run is null || (!IsAdmin(user) && (owner is null || run.Owner is null || run.Owner != owner)))
                    return Results.NotFound();

                return StreamRunEvents(id, registry, events);
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        return api;
    }

    /// <summary>A run as the REST surface shows it (status, steps, and what it is for).</summary>
    private static object View(RunRegistry.RunRecord run) => new
    {
        runId = run.RunId,
        mode = run.Mode,
        projectId = run.ProjectId,
        taskId = run.TaskId,
        prompt = run.Prompt,
        status = run.State.ToString().ToLowerInvariant(),
        startedAt = run.StartedAt,
        completedAt = run.CompletedAt,
        completedSteps = run.CompletedSteps,
        totalSteps = run.TotalSteps,
        summary = run.Summary
    };

    /// <summary>The project a run belongs to: a project-mode run's <c>projectId</c>; an ad-hoc run has none.</summary>
    public static string? ProjectOf(KoboldRunRequest request, string mode) =>
        string.Equals(mode, "project", StringComparison.OrdinalIgnoreCase) ? request.ProjectId : null;

    /// <summary>How often an idle stream sends a comment line, keeping proxies from closing it, and how often it asks
    /// the registry whether a run ended without delivering its terminal event.</summary>
    public static TimeSpan SseHeartbeat { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The run's stream on Birko's SSE result (TASK-138), which sends the headers, the heartbeat and the frames, stops
    /// after the terminal frame and detaches the subscription however the stream ends. Subscribed before returning,
    /// so a client that has the headers is already receiving events.
    /// </summary>
    private static IResult StreamRunEvents(Guid id, RunRegistry registry, RunEvents events)
    {
        var subscription = events.Subscribe(id, out var reader);
        return SseResults.Stream(
            RunFramesAsync(id, registry, reader),
            frame => new SseEvent
            {
                Id = frame.Seq.ToString(CultureInfo.InvariantCulture),
                Event = frame.Type,
                Data = JsonSerializer.Serialize(frame, KoboldWireMessage.JsonOptions)
            },
            isTerminal: frame => frame.Type is "kobold_complete" or "error",
            options: new SseStreamOptions { HeartbeatInterval = SseHeartbeat },
            owns: subscription);
    }

    /// <summary>
    /// The run's frames, the same as the <c>/kobold</c> WebSocket's. A run that ended before the subscription existed
    /// (there is no replay), or ended without a terminal event (a start that failed), gets its ending from the registry.
    /// </summary>
    private static async IAsyncEnumerable<KoboldWireMessage> RunFramesAsync(Guid id, RunRegistry registry,
        ChannelReader<KoboldRunEvent> reader, [EnumeratorCancellation] CancellationToken ct = default)
    {
        while (true)
        {
            if (registry.Get(id) is { IsTerminal: true } ended && !reader.TryPeek(out _))
            {
                yield return TerminalFrame(ended);
                yield break;
            }

            bool readable;
            using (var recheck = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                recheck.CancelAfter(SseHeartbeat);
                try { readable = await reader.WaitToReadAsync(recheck.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
            }

            if (!readable)
            {
                // The stream completed; the check above ends it once the registry has folded the run's end
                await Task.Delay(50, ct);
                continue;
            }

            while (reader.TryRead(out var evt))
            {
                yield return KoboldWireMessage.From(evt);
                if (evt is RunCompletedEvent or RunErrorEvent)
                    yield break;
            }
        }
    }

    /// <summary>The closing frame for a run that had already ended, rebuilt from its registry record.</summary>
    private static KoboldWireMessage TerminalFrame(RunRegistry.RunRecord run) =>
        run.State == RunRegistry.RunState.Completed
            ? new KoboldWireMessage
            {
                Type = "kobold_complete", RunId = run.RunId, FinalStatus = run.Summary,
                CompletedSteps = run.CompletedSteps, TotalSteps = run.TotalSteps
            }
            : new KoboldWireMessage { Type = "error", RunId = run.RunId, Message = run.Summary };

    private static bool IsAdmin(ICurrentUser user) => user.SeesEverything(KoboldLairPermissionChecker.ViewAll);
}
