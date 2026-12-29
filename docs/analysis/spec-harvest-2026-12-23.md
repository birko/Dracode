# Suspected bugs from the first spec harvest, 2026-12-23

Raised while harvesting `docs/specs/` from the code at 5e2e449 (TASK-236), filed under EPIC-022. Each says its state:
confirmed with its task, already fixed, a duplicate, or dropped with the reason. The last 167 were settled on 2026-12-29 (TASK-359),
by reading the code at 433f1a4b. Nothing was run during the harvest or that pass.

## task-scheduling-and-state

### SH-1: An area holding a BlockedByFailure task plus an Unassigned task that waits on it is unloaded and never gets a Drake again, so the project stalls

- **Where:** `DraCode.KoboldLair.Server/Services/DrakeExecutionService.cs:627`
- **State:** confirmed, TASK-373

Frontend area: F1 depends on backend api-1 (Failed), so F1 is BlockedByFailure; F2 is Unassigned and depends on F1. HasTasksNeedingADrake (line 572) does not count BlockedByFailure, so MayUnloadIdleDrake is true and the Drake is removed. api-1 is later retried and Done. IsAreaFullyBlocked looks only at Unassigned tasks: F2's dependency F1 is not Done, so it returns true and no Drake is created. Only a Drake turns F1 back to Unassigned, so both tasks wait for good and the project stays InProgress. BatchTaskTool.reset_blocked also misses F1 while any other area of the project has a live Drake.

### SH-2: Parallel execution mode runs its step batches in the project's main workspace instead of the task's feature worktree

- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs:1792`
- **State:** confirmed, TASK-355

Planning:ExecutionMode = parallel and a task with a feature branch. ExecuteTaskAsync redirects only the initial Kobold to the worktree (line 1436). That Kobold is then removed, and ExecuteStepBatchAsync summons new ones whose working directory is ResolveWorkspacePath(), never the worktree. The code lands in the main workspace, while CompleteOrphanedTaskAsync commits in the worktree, finds nothing to commit and leaves the task Done with nothing on the feature branch.

### SH-3: Parallel execution mode skips step batches that hit the Kobold limit and starts the next group anyway

- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs:1702`
- **State:** confirmed, TASK-402

ExecutionMode = parallel, MaxParallelSteps 3 and the project's Kobold limit 1 (both defaults). A group of 3 independent steps makes 3 batches. SummonKoboldAsync can return null at the limit, so ExecuteStepBatchAsync returns null. Null results are ignored and are not a group failure, so the next group starts although steps it depends on are still Pending.

### SH-4: Parallel execution mode never releases the feature worktree it acquired

- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs:1545`
- **State:** confirmed, TASK-402

AcquireWorktree runs at line 1451, but the parallel branch returns at line 1545, before ReleaseWorktreeAsync at line 1601 (the finally block does not release). The user count stays above zero, so later releases, including the one in CompleteOrphanedTaskAsync, keep the worktree because another task is still running in it. It is never cleaned up while that Drake lives.

### SH-5: The per-project Kobold limit can be exceeded when several ready tasks start together

- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs:396`
- **State:** confirmed, TASK-378

Limit 1 and two ready tasks started in the same cycle. CanCreateKoboldForProject counts only Assigned or Working Kobolds that carry the project id, which is set by AssignTask at line 736. Between check and assignment, SummonKoboldAsync awaits decision-store reads (lines 405 and 408), and nothing reserves the place. Both tasks can pass the check and both get a Kobold. Traced in the code, not reproduced.

### SH-6: Reassigning a running task does not stop its run, which later overwrites the reassignment

- **Where:** `DraCode.KoboldLair/Agents/Tools/BatchTaskTool.cs:240`
- **State:** confirmed, TASK-378

batch_task_operations reassign on a Working task calls only UnsummonKobold; it neither cancels the run nor marks the Kobold as settled, as TakeTaskFromItsKobolds does for a cancel. The old run goes on, and its final SyncTaskFromKoboldAsync writes Done or Failed over the Unassigned task. The new agent type never runs it, although the reply says it will be picked up on the next cycle.

### SH-7: reset_blocked refuses a project name although its description and example offer one

- **Where:** `DraCode.KoboldLair/Agents/Tools/BatchTaskTool.cs:150`
- **State:** already fixed. ResetBlocked now looks up through CallerProjects.Find, which matches id, name or folder name; changed from ProjectService.GetProject in TASK-360/TASK-347 (7820797b).

{"action":"reset_blocked","project":"my-project"}: GetProject matches by id only (GetById compares p.Id), so the reply is "Project 'my-project' not found."

### SH-8: batch_task_operations and set_task_priority act on every user's projects

- **Where:** `DraCode.KoboldLair/Agents/Tools/BatchTaskTool.cs:92`
- **State:** confirmed, TASK-360

Both tools walk ProjectService.GetAllProjects() and are built in DragonService (lines 692 and 734) without the session's visible projects, which cancel_task does receive. With sign-in on, a user who is not an admin can list another user's blocked tasks with list_blocked, and reassign or reprioritise their tasks by id (SetTaskPriorityTool.cs line 105).

### SH-9: A finished area with a cancelled task keeps its Drake for the life of the server

- **Where:** `DraCode.KoboldLair.Server/Services/DrakeExecutionService.cs:475`
- **State:** confirmed, TASK-373

Area with 9 Done and 1 Cancelled tasks. Removal needs DoneTasks == TotalTasks, and GetStatistics does not count Cancelled as done, while IsAreaComplete and CountTasksFromAllFiles do. The project moves to AwaitingVerification and is no longer processed, so the Drake stays loaded and monitoring rewrites its task file every 60 seconds until a restart or a project reset.

### SH-10: Log replay leaves the old retry error on a task it restores to Done

- **Where:** `DraCode.KoboldLair/Orchestrators/TaskStateStore.cs:273`
- **State:** confirmed, TASK-373

Failure recovery saves a retried task with the message "Retry 1/5 - Previous error: ...". The rerun succeeds, Done and its commit are logged, and the server is killed before the save. ReplayAsync calls UpdateTask(Done) without ClearError, which UpdateAsync does at line 81. The task is Done but keeps the message, so the Markdown shows "error" and lists it under Errors.

## web-client

### SH-11: A merge git refuses for a reason other than conflicts is shown as a conflict with an empty file list

- **Where:** `DraCode.KoboldLair.Client/src/views/git-tab.ts:280`
- **State:** confirmed, TASK-405

The server answers 409 { error: 'merge_failed', message, conflicts: [] } for a dirty working tree or a git refusal (GitEndpoints.cs:70). The client treats every 409 as a conflict without reading 'error', so it shows '... Nothing in the repository changed. It conflicts in:' followed by an empty list.

### SH-12: The result of a merge can appear under a different branch

- **Where:** `DraCode.KoboldLair.Client/src/views/git-tab.ts:280`
- **State:** confirmed, TASK-405

Confirm the merge of branch A, then click branch B while the POST is running. open(B) resets _merge to idle; A's 409 or failure then sets _merge to conflict/failed with no check of the branch, and detailHtml renders it in B's detail. If A's merge succeeds instead, B's opened diff is closed (_diff = none).

### SH-13: Loading a saved layout that has no Dragon width keeps the current dragged width

- **Where:** `DraCode.KoboldLair.Client/src/views/project-workspace.ts:341`
- **State:** confirmed, TASK-407

captureLayout leaves out 'splits' when Dragon is at its default width. Save layout X at the default, drag Dragon to another width, load X: layoutStore.update gets splits undefined and keeps the present ones (layout-store.ts:63), so Dragon stays at the dragged width instead of the default.

### SH-14: Average task time can read '1 min 60 s' or '60 s'

- **Where:** `DraCode.KoboldLair.Client/src/views/stats-tab.ts:45`
- **State:** confirmed, TASK-407

duration() floors the minutes and rounds the seconds separately. The server sends averageDurationSeconds rounded to 0.1: 119.6 gives '1 min 60 s', and 59.7 gives '60 s' (line 43).

### SH-15: With sign-in not required, the homepage and project workspace still ask the person to sign in

- **Where:** `DraCode.KoboldLair.Client/src/views/home-view.ts:245`
- **State:** confirmed, TASK-380

authRequired false and no token: routes.ts lets every screen open and login-view says 'This server does not require signing in' with a link 'Open the projects', but that link leads to 'Sign in to see your projects.' project-workspace.ts:188 does the same. The server maps /api/v1 and the auth endpoints only when JWT is enabled (server Program.cs:1191), so with JWT off there is no way to see projects. CLAUDE.md says the screens work without sign-in, as the dock does.

### SH-16: An unreachable server is reported as 'The server answered 0.'

- **Where:** `DraCode.KoboldLair.Client/src/views/home-view.ts:259`
- **State:** confirmed, TASK-407

Birko's ApiClient does not throw on a network error; it returns { ok: false, status: 0, data: null } (Birko.Web.Core/src/http/api-client.ts, fetch catch). The views treat that as an HTTP status, so with the server stopped the homepage reads 'Could not load your projects. The server answered 0.' The same pattern is in the workspace, board, runs, git, stats, settings and spec views.

### SH-17: One failed reload after a stream reconnect replaces a live run view for good

- **Where:** `DraCode.KoboldLair.Client/src/views/run-view.ts:130`
- **State:** confirmed, TASK-407

After a dropped stream reconnects, load(false) reads the run again. If that GET fails once (5xx or status 0), _error is set and render() shows only the error. _error is never cleared, and load() runs again only on another reconnect, which does not clear it either, so the view stays on the error although the stream is connected and frames keep arriving.

### SH-18: An orchestrator's provider cannot be cleared back to the default, though the field is clearable and offers it

- **Where:** `DraCode.KoboldLair.Client/src/views/agent-providers-tab.ts:195`
- **State:** confirmed, TASK-383

The provider select is clearable with the placeholder 'The default provider', and the tab says the default is used by any agent with no provider of its own. Clearing Wyrm's provider and saving answers 'Wyrm needs a provider.' and stops. Orchestrators earlier in the list that had changed are already saved by then.

### SH-19: The server selector's 'Test Connection' always reports success

- **Where:** `DraCode.KoboldLair.Client/src/components/server-selector.ts:571`
- **State:** dropped. The code is as described, but unreachable: no view, route or shell template renders <server-selector>, it is only exported and registered. Dead code to delete rather than a bug a person meets.

testServerConnection never opens a connection: for any URL it announces 'Connection to <name> successful!' after 1 second (marked TODO). No screen renders this component today.

## requirements-chat

### SH-20: A session is resumed by id with no ownership check, and its owner is overwritten by the new caller

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:427`
- **State:** confirmed, TASK-345

User B connects to /dragon?sessionId=<A's live session id>. The branch only checks LastActivity, then sets OwnerSub/IsAdmin to B and replays A's whole conversation. Needs A's GUID session id, but MayControlSession shows sessions are meant to be per owner.

### SH-21: A specification written in a reply that is not delivered is never registered as a project

- **Where:** `DraCode.KoboldLair.Server/Services/DragonRequestQueue.cs:614`
- **State:** confirmed, TASK-374

CheckForNewSpecifications runs only as OnResponseCallback after a successful send. If the client disconnected during the reply (SendResponseAsync returns early on a closed socket), or the reply ended in a timeout or error, it does not run. The next message searches only for specs written since its own QueuedAt, and RegisterProject has no other caller but REST create, so the folder stays without a project.

### SH-22: The new-specification check looks at every project folder, so one session can pick up another session's or user's specification

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:1655`
- **State:** confirmed, TASK-360

Users A and B chat at once; B's Sage (or a REST edit) writes specification.md while A's reply runs. A's check returns the newest specification.md under ProjectsPath: A gets specification_created with B's path, a non-selected session moves CurrentProjectFolder to B's folder, and an unregistered spec is registered with A as owner.

### SH-23: First project load from the chat overwrites the project's saved conversation

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:992`
- **State:** confirmed, TASK-379

Session with no select_project/select_home: the welcome and the user's message are already in MessageHistory when Dragon loads a project (CurrentProjectFolder was null, so not a switch and nothing is cleared). The saved history is only merged when MessageHistory.Count == 0, so it is not; the next TrackMessage (line 2109) saves the short session history over the project's saved conversation.

### SH-24: In an opened project, creating a spec whose name matches another project (or registering an import) silently moves the session and saves this conversation over the other project's

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:845`
- **State:** confirmed, TASK-379

Client selected project A; Sage calls create with a name matching existing project B. ResolveProjectFolder sets session.CurrentProjectFolder to B without checking SelectedByClient and without loading B's history; the reply is then saved by TrackMessage under B's folder with A's message list. Seeker's registerExistingProject callback (line 657) moves the folder the same way.

### SH-25: Partial name matching sends a new project's specification into an unrelated, possibly another user's, project folder

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:841`
- **State:** confirmed, TASK-347

Project 'shop' exists and the person asks for a new project 'shop-admin'. FindProjectByName matches by containment over all projects of all owners, so the folder of 'shop' is returned and create fails with "Specification 'shop-admin' already exists" (or writes into 'shop' when it has no spec).

### SH-26: After a reconnect the client gets no streamed text or progress: agent callbacks still hold the old socket

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:531`
- **State:** confirmed, TASK-379

dragonCallback and the council callbacks capture the webSocket of the connection that created the agents. The resume branch (line 481) never sets them again, so after session_resumed all dragon_stream and dragon_thinking messages go to the closed socket; only dragon_message and dragon_status reach the new one.

### SH-27: Dragon keeps the previous project's external paths when the next project has none, or when the last path is removed

- **Where:** `DraCode.KoboldLair/Agents/DragonAgent.cs:256`
- **State:** confirmed, TASK-364

UpdateProjectContext replaces Options.AllowedExternalPaths only when the new list is non-empty. Select project A with path X, then project B with an empty list: Dragon's read_file/list_files can still read X. The same after Keeper removes a project's only path.

### SH-28: Warden's tools are not limited to the caller's own projects

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:2461`
- **State:** confirmed, TASK-360

A non-admin user asks for failed projects, agent status, project_progress all, task details, workspace, notifications, verification, pause/cancel or retry: these callbacks and tools use _projectService.GetAllProjects()/GetProject with no owner filter (also lines 678-723, 2469, 2485; ProjectProgressTool.cs:223; ViewTaskDetailsTool.cs:452; ViewWorkspaceTool.cs:287), while the decision, cancel_task and Keeper tools filter by GetVisibleProjects.

### SH-29: list_projects always shows 0 features and never the draft-features warning

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:2380`
- **State:** confirmed, TASK-386

SpecificationService.PersistFeaturesAsync writes specification.features.json as an object with a 'features' list; GetFeatureCountForProject deserializes it as List<object>, throws and returns 0. The pending count (line 2418) requires Status to be a JSON string, but FeatureStatus is written as a number, so it is 0 too.

### SH-30: Pending project notifications are practically never sent on connect

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:1999`
- **State:** confirmed, TASK-379

SendPendingNotificationsAsync returns when CurrentProjectFolder is empty, and its only caller is SendWelcomeAsync, which runs on a new session's first client_ready or on an empty home, where the folder is null. select_project does not call it, although its comment says project switches do. An unread feature_branch_ready is therefore not delivered in the chat.

### SH-31: reload drops the opened project's file context

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:2139`
- **State:** confirmed, TASK-379

With a project selected, the client sends reload: CreateSessionAgents builds a new Dragon with the default working directory ./workspace, and UpdateProjectContext is not called, while the session stays on the project. Dragon's read_file/list_files then look in ./workspace.

### SH-32: Any chat user can change Dragon's provider for the whole server with reload

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:2137`
- **State:** already fixed on main (checked 2026-12-24)

A non-admin sends { type: 'reload', provider: 'x' }: SetProviderForAgent changes and persists the server-wide user settings with no permission check; the settings pages require manage_config for the same change.

### SH-33: view_workspace tree can list folders outside the project

- **Where:** `DraCode.KoboldLair/Agents/Tools/ViewWorkspaceTool.cs:98`
- **State:** confirmed, TASK-363

path is combined with the project folder without a check: path '..' lists the other projects' folders, and an absolute path such as C:/Users replaces the base entirely.

### SH-34: show_areas in view_task_details list has no effect for a boolean true

- **Where:** `DraCode.KoboldLair/Agents/Tools/ViewTaskDetailsTool.cs:169`
- **State:** confirmed, TASK-398

The schema declares a boolean; both a bool and a JsonElement true give 'True' from ToString(), which is compared with 'true', so the By Area section appears only when the model sends the string 'true'.

### SH-35: Progress and task lists leave out areas whose supervisor is unloaded

- **Where:** `DraCode.KoboldLair/Agents/Tools/ProjectProgressTool.cs:302`
- **State:** confirmed, TASK-398

Task files are read only when live Drakes hold no tasks at all. DrakeExecutionService removes the Drake of a finished area, so a project with backend done (10/10) and frontend running (0/10) reports 0/10 instead of 10/20. Same in ViewTaskDetailsTool.cs:422, where a task of the unloaded area is also 'not found'.

### SH-36: Asking Sentinel about an unknown project creates its folder and a git repository

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:668`
- **State:** confirmed, TASK-360

Sentinel's getProjectFolder calls CreateProjectFolder(name), which creates {ProjectsPath}/{sanitized name} and initialises git. A read-only git_status with a misspelt project name leaves a new empty repository and answers for it instead of 'not found'.

## implementation-planning

### SH-37: modify_plan never works when a model calls it: it requires 'operation' and 'reason' to be .NET strings, but tool arguments arrive as JsonElement values.

- **Where:** `DraCode.KoboldLair/Agents/Tools/ModifyPlanTool.cs:124`
- **State:** confirmed, TASK-398

Birko's ContentBlock.ToolUse deserializes arguments to Dictionary<string, object>, so every value is a JsonElement, and Agent passes that dictionary to ExecuteAsync unchanged. `operationObj is not string` is then always true. With Planning:AllowPlanModifications=true, any call such as {operation:'skip',reason:'x',step_number:2} answers "Error: Missing or invalid 'operation' parameter." UpdatePlanStepTool handles JsonElement; this tool does not.

### SH-38: A plan revision can produce two steps with the same Index, because kept completed steps keep their old numbers while new steps are numbered from completedCount+1.

- **Where:** `DraCode.KoboldLair/Agents/KoboldPlannerAgent.cs:797`
- **State:** confirmed, TASK-389

Plan: step 1 completed, step 2 failed, step 3 completed, then a WrongApproach escalation. The kept steps have Index 1 and 3, nextIndex is 3, so the new first step also gets Index 3. update_plan_step uses the array position, while the prompts, the coherence check (Steps.First(s => s.Index == r.Step)), modify_plan and the parallel batch assignment (s.Index - 1) use Index, so they can hit the wrong step.

### SH-39: A plan revision drops steps that were auto-skipped because of the failed step, and the planner is not told they existed.

- **Where:** `DraCode.KoboldLair/Agents/KoboldPlannerAgent.cs:739`
- **State:** confirmed, TASK-389

Step 2 fails for good and steps 3 and 4 are auto-skipped as 'Blocked: dependency on failed step 2'. The prompt's 'Steps That Need Revision' excludes every Skipped step, and the merged plan keeps only Completed steps plus the new ones. The work of steps 3 and 4 is gone from the plan unless the planner derives it again from the task text.

### SH-40: Planner settings are never read: Planning:PlannerProvider, PlannerModel, MaxPlanningIterations, SavePlanProgress and ResumeFromPlan have no effect.

- **Where:** `DraCode.KoboldLair/Factories/DrakeFactory.cs:281`
- **State:** confirmed, TASK-411

A search of the solution's non-test code finds these KoboldLairConfiguration properties only at their declarations (and three of them in appsettings.json). The planner is built from GetProviderSettingsForAgent("kobold"), and CreatePlanAsync always uses the constant PlannerTurns (8). Setting PlannerProvider=claude or MaxPlanningIterations=5 changes nothing, although the documentation describes both.

### SH-41: When a failed plan is replaced, the task's own files are flagged as being worked on by other agents.

- **Where:** `DraCode.KoboldLair/Services/SharedPlanningContextService.cs:252`
- **State:** confirmed, TASK-390

Drake registers the Kobold for the task while summoning it, before EnsurePlanAsync. On a retry the stored plan is Failed, so a new plan is made, but GetFilesInUseAsync loads that same failed plan for the registered agent and adds its CurrentStep files. The planner's prompt then marks exactly the files the task must fix as 'in use' and says to avoid them. The current task is not excluded.

### SH-42: Two tasks of one project saving plans at the same time can lose one plan-index.json entry.

- **Where:** `DraCode.KoboldLair/Services/KoboldPlanService.cs:431`
- **State:** confirmed, TASK-403

The lock covers the index read and the index write separately, not the read-change-write. Tasks A and B save their first plans together: both read the same index, A writes {A}, B writes {B}, and A's entry is missing until A's plan is saved again. Until then LoadConversationCheckpointAsync finds no checkpoint for A, DeleteConversationCheckpointAsync does nothing, and with no database row the plan itself is not found.

### SH-43: Disposing the plan service discards queued plan saves, although its comment says they are flushed.

- **Where:** `DraCode.KoboldLair/Services/KoboldPlanService.cs:1017`
- **State:** confirmed, TASK-388

KoboldPlanService.Dispose calls PlanSaveQueue.Dispose, which only cancels the worker; the save after Task.Delay is then skipped, and FlushAsync is not called. ShutdownFlushService does not flush plans either. A debounced save with no later flush, such as Drake.ClearEscalationsForTaskAsync on a retry, is lost if the server stops within the 2.5 s debounce.

### SH-44: On PostgreSQL, plans of tasks with a text over 500 characters cannot be stored in the database.

- **Where:** `DraCode.KoboldLair/Data/Entities/PlanEntity.cs:26`
- **State:** confirmed, TASK-403

TaskDescription is [MaxLengthField(500)], which the PostgreSQL connector creates as VARCHAR(500). SqlPlanRepository writes plan.TaskDescription uncut, and Drake assigns the task's FullText (title plus full description). PostgreSQL refuses a longer value; SaveWholePlanAsync logs a warning and only the files are written. Traced in code, not run against PostgreSQL. SQLite does not enforce the length.

### SH-45: A step rewritten by the coherence check keeps its old ExpectedContent.

- **Where:** `DraCode.KoboldLair/Services/PlanCoherence.cs:156`
- **State:** confirmed, TASK-389

With Planning:CoherenceCheck on, step 4 expects 'GetUserById' and is rewritten to use another name and file. Apply replaces the title, description and files but not ExpectedContent, and the check is neither shown it nor asked for it. ContentExpectationValidator then fails the finished step, so it is never auto-advanced.

### SH-46: For an imported project, module APIs given to the planner can come from other branches' worktrees inside the repository.

- **Where:** `DraCode.KoboldLair/Models/Agents/PlanningContextGatherer.cs:150`
- **State:** confirmed, TASK-355

An imported project's workspace is its SourcePath, and feature worktrees live in SourcePath/.worktrees. IsModuleSource ignores only .git, node_modules, bin, obj, .vs and test folders. A task without a feature, planned while a worktree exists, can get signatures listed as .worktrees/feature-x/..., and these use up part of the 30-file limit. The workspace file list has the same gap (FirstPromptBudget.IgnoredDirectories).

### SH-47: Registered agents do not expire after 120 minutes as the comments say.

- **Where:** `DraCode.KoboldLair/Services/SharedPlanningContextService.cs:110`
- **State:** confirmed, TASK-390

Only the _agentCache entry has the 120-minute expiry, and nothing reads that cache. GetActiveAgentsAsync and GetFilesInUseAsync read _activeAgentContexts, which has no expiry. A Kobold that ends without being unregistered (a run ended Incomplete or parked is not unregistered by the completion sync) stays active, and its task's current files stay 'in use', until the server restarts or the task's plan moves on.

## project-registry

### SH-48: Resetting an imported project deletes files in the person's own source repository

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1136`
- **State:** confirmed, TASK-342

ResetProjectAsync takes its folder from ResolveProjectFolder, which returns Metadata SourcePath for an imported project. It then deletes tasks/, workspace/, .worktrees/, analysis.md, analysis.json and others there. An imported repo with its own tasks/ or workspace/ folder loses it. KoboldLair's generated files under Paths.Output (projects path) are not deleted.

### SH-49: An imported project's agents stay disabled until the server restarts, so it is not analysed or executed

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1457`
- **State:** confirmed, TASK-355

RegisterExistingProject never enables project.Agents (AgentConfig.Enabled defaults to false), while RegisterProject does at line 229 for exactly this reason. Import, write a spec and approve while the server runs: Wyrm runs (it checks no flag), then WyvernProcessingService skips the project as 'Wyvern disabled' until InitializeProjectConfigurationsAsync runs at the next start.

### SH-50: External paths found at import are not usable until a restart

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1549`
- **State:** already fixed. RegisterExistingProject now calls SandboxModes.RelaxForGrantedPaths(project.Security) after AutoConfigureExternalPaths and before saving. Added by TASK-364 (d2d3356b).

AddExternalPathToProject adds to AllowedExternalPaths directly and does not call SandboxModes.RelaxForGrantedPaths, as AddAllowedExternalPathAsync does. The project stays in 'workspace' mode, for which Drake.GrantedPathsFor returns nothing, until RelaxProjectsWithGrantedPathsAsync runs at the next start.

### SH-51: With the Wyrm agent disabled, a fully successful analysis is repeated every cycle

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:767`
- **State:** confirmed, TASK-377

wyrmEnabled=false and no pending areas: status is set back to WyrmAssigned. WyvernProcessingService picks up every WyrmAssigned project with Wyvern enabled, PendingAreas is empty, so a full model analysis runs again and may add tasks again each cycle. Nothing compares LastProcessedContentHash, and WyrmProcessingService itself never checks the Wyrm flag.

### SH-52: A specification change while the project is AwaitingVerification does not trigger re-analysis

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1263`
- **State:** confirmed, TASK-385

MarkSpecificationModified acts only on Analyzed, InProgress and Completed. Edit the specification while the status is AwaitingVerification: nothing is marked, verification passes and the project becomes Completed with the new text never analysed. The same holds for Failed.

### SH-53: Reset leaves the project's task rows (and plan rows and decisions) in the database

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1158`
- **State:** confirmed, TASK-375

ResetProjectAsync deletes the tasks/ folder but never calls _taskRepository.DeleteTaskAsync, which only delete and overturn do. After a reset, GET /projects task counts (ITaskRepository.GetByProjectAsync) still include the old tasks, and ReanalyzeAfterOverturnAsync counts old Done rows as started and refuses to re-analyse.

### SH-54: Reset without keep_history does not clear the Dragon conversation

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1186`
- **State:** confirmed, TASK-368

Only dragon-history.json is deleted, but the server stores and loads conversations in the dragon_history table (SqlHistoryRepository, DragonService.LoadProjectHistoryAsync). keep_history=false therefore keeps the conversation. DeleteProjectAsync does not remove the row either, and it is keyed by folder, so a new project of the same name loads the deleted project's conversation.

### SH-55: Reset deletes the project's features while saying only analysis, tasks, plans and workspace are cleared

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1162`
- **State:** confirmed, TASK-375

specification.features.json is deleted: all features, their decision ledgers, the specification id and its version. The reset_project description and confirmation text name only analysis, tasks, plans and workspace and say the specification is preserved, so a person confirming a reset loses the features unannounced.

### SH-56: Approval stores a specification path relative to the projects path, but readers resolve it against the working directory

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1612`
- **State:** confirmed, TASK-385

Project with empty Paths.Specification and specification.md in its folder, projects path ./projects: './my-app/specification.md' is stored. SqlProjectRepository does not resolve it (only the unused JSON repository does), and LoadSpecificationForAnalysisAsync, AnalyzeProjectAsync (File.ReadAllTextAsync) and WyrmProcessingService open it from the working directory, where it does not exist.

### SH-57: Any signed-in caller can read and change any project's configuration over /wyvern

- **Where:** `DraCode.KoboldLair.Server/Services/CommandHandlers/ProjectConfigCommandHandler.cs:131`
- **State:** confirmed, TASK-344

get_all_project_configs, get_project_config_full, update_project_config_full, toggle_agent, delete_project_config and the rest look a project up by id only. WebSocketCommandHandler passes the caller to cancel_dragon_request alone, and the endpoint only requires authorization. A non-owner can change another owner's agents and allowed external paths; REST answers 404 for the same project.

### SH-58: Dragon's pause, resume, suspend, cancel, reset, approve and delete tools act on other people's projects

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:835`
- **State:** confirmed, TASK-360

SetExecutionState, ResetProjectAsync, ApproveProjectAsync and RetryAnalysis look up by id or name over all projects, and DragonService passes them to the council unscoped (setExecutionState, resetProject; DeleteProjectTool's getProject by id). A non-admin naming another owner's project can cancel or reset it. REST and manage_agents check ownership.

### SH-59: Importing under a name another person uses attaches the session to that person's project and reports success

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1447`
- **State:** already fixed on main (checked 2026-12-24)

RegisterExistingProject returns byName.Id (or the project with the same source path) with no owner check. add_existing_project then replies 'registered ... Status: Prototype' though nothing was created, and DragonService sets session.CurrentProjectFolder to the other owner's folder.

### SH-60: Full configuration update stores unvalidated limits, sandbox modes and external paths

- **Where:** `DraCode.KoboldLair.Server/Services/CommandHandlers/ProjectConfigCommandHandler.cs:180`
- **State:** confirmed, TASK-363

update_project_config_full with kobold.maxParallel 0 or -1, or security.allowedExternalPaths ['C:\\'], is saved as sent. ProjectConfigValidator is registered in Program.cs but nothing resolves it, and the root and relative path refusal in SqlProjectRepository.ResolveExternalPath is bypassed.

### SH-61: update_agent_config ignores a model sent without a provider but reports success

- **Where:** `DraCode.KoboldLair.Server/Services/CommandHandlers/ProjectConfigCommandHandler.cs:262`
- **State:** confirmed, TASK-383

{agentType:'kobold', model:'x'} with no provider: SetProjectProviderAsync is skipped, nothing is stored and the reply is success 'kobold configuration updated'. A null provider, meant to return to the default, is ignored the same way.

### SH-62: A person's choice to disable Wyrm, Wyvern and Drake is undone at the next restart

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1786`
- **State:** confirmed, TASK-377

Disable all three on a project whose Wyvern has no provider override (the default). InitializeProjectConfigurationsAsync takes that as 'never configured', enables all five agents and pins the current global providers on the project.

### SH-63: An external path given with a trailing separator cannot be removed

- **Where:** `DraCode.KoboldLair/Data/Repositories/Sql/SqlProjectRepository.cs:377`
- **State:** confirmed, TASK-364

Adding 'C:\\libs\\' stores 'C:\\libs' (ResolveExternalPath trims it). Removing 'C:\\libs\\' compares Path.GetFullPath's 'C:\\libs\\' with the stored value, finds no match and reports the path was not in the allowed list, so access stays.

### SH-64: The block form of go.work is not understood

- **Where:** `DraCode.KoboldLair/Services/ProjectReferenceDiscoverer.cs:448`
- **State:** confirmed, TASK-411

'use (' followed by './a' and '../b' lines: the first line yields a reference named '(' and the directory lines are skipped, so the external module ../b is neither listed by the scan nor granted at import.

## project-analysis

### SH-65: Features never reach InProgress or Completed, so the feature-branch-ready notification is never raised

- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs:1887`
- **State:** confirmed, TASK-351

Drake passes statuses keyed by TaskRecord.Id, a GUID (TaskRecord.cs:8). Wyvern.UpdateFeatureStatus (Wyvern.cs:340-376) looks them up by the analysis task id ('api-1'). No lookup ever matches, so a feature whose tasks are all Done stays AssignedToWyvern. The existing test passes only because it hands in 't-1' keys itself. No other code sets these two statuses.

### SH-66: Re-analysing a changed specification that needs no new task sends the project to Failed

- **Where:** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:830`
- **State:** confirmed, TASK-354

An analysed project whose tasks are all planned gets a text-only specification edit (no Ready or Draft feature). The prompt lists the existing tasks with 'do NOT re-emit; create tasks only for New Features'. The obedient reply has no tasks, so the analysis throws 'contained no tasks' and ProjectService marks the project Failed.

### SH-67: Wyrm's pre-analysis never sees the project's features

- **Where:** `DraCode.KoboldLair.Server/Services/WyrmProcessingService.cs:99`
- **State:** confirmed, TASK-386

It reads 'name', 'priority', 'description' and 'status' as camelCase strings. SpecificationService.PersistFeaturesAsync writes features with default options: 'Name', 'Status' and so on, with Status as a number. The case-sensitive TryGetProperty('name') finds nothing, so the 'Defined Features' section is never added.

### SH-68: With the Wyrm agent disabled, a project is analysed again every minute without end

- **Where:** `DraCode.KoboldLair.Server/Services/WyvernProcessingService.cs:56`
- **State:** duplicate of SH-51, TASK-377

Wyvern on, Wyrm off, status WyrmAssigned: ProjectService.AnalyzeProjectAsync runs the full analysis, then keeps WyrmAssigned because wyrmEnabled is false (ProjectService.cs around 760-775). PendingAreas is empty, so the next cycle runs a full model analysis again. The project never becomes Analyzed. WyrmProcessingService also never checks the Wyrm enabled flag, so disabling it does not stop the pre-analysis.

### SH-69: A task with a duplicate id is silently dropped when task files are written

- **Where:** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:1173`
- **State:** confirmed, TASK-387

If a one-reply breakdown uses 'core-1' in two areas, or a re-analysis reuses an existing id for new work, the second task is skipped with no log, because existingTaskIds already holds the id. Only analyses made in parts rename clashing ids. The feature is still marked AssignedToWyvern, so its work is lost.

### SH-70: A new task can depend for ever on a task skipped as already Done

- **Where:** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:1173`
- **State:** confirmed, TASK-387

A re-analysis returns 'x-5' with the same name as a Done task 'x-1', plus 'x-6' depending on 'x-5'. ValidateAndFixTaskDependencies keeps the dependency because x-5 is in the analysis. CreateTasksAsync then skips x-5 by name, so no task file holds [x-5]. ReadyTaskScheduler finds x-6's dependency neither done nor failed, and x-6 never becomes ready.

### SH-71: Feature branches of imported projects are created in the wrong repository, so their worktrees fail

- **Where:** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:306`
- **State:** confirmed, TASK-355

CreateFeatureBranchAsync creates the branch in _outputPath, the KoboldLair folder (git-initialised by CreateProjectFolderAsync). WorktreeManager.GetProjectFolder uses the imported SourcePath, and 'git worktree add <path> <branch>' there fails because the branch does not exist. SetupFeatureBranchWorktreeAsync logs 'Failed to create worktree' and the task gets no isolated feature worktree.

### SH-72: A project's own Wyrm provider and model are ignored by the pre-analysis

- **Where:** `DraCode.KoboldLair/Factories/WyrmFactory.cs:132`
- **State:** confirmed, TASK-377

GetProviderSettings asks only GetProviderSettingsForAgent('wyrm'), the server-wide setting. A project with agents.wyrm.provider or model set still runs on the global one. The override is passed only to the Wyvern constructor, which stores it and never uses it.

### SH-73: An analysis fails when it returns only questions that do not pass the checks

- **Where:** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:937`
- **State:** confirmed, TASK-387

In an analysis made in parts, an outline with areas and one question missing its recommended answer returns early with the areas empty. Askable then drops the question, and the 'no tasks' check throws, so the project goes to Failed instead of being planned without questions. The one-reply path does the same when the reply has only invalid questions and empty areas.

### SH-74: The analysis's total task count is the model's own number, not a count

- **Where:** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:827`
- **State:** confirmed, TASK-387

The output format shows "totalTasks": 15. A one-reply analysis that returns 15, or omits the field, with 9 tasks is stored and shown as 15 or 0 in analysis.md, view_analysis and the hierarchy view. Only WyvernAnalysisParts.Add recounts.

### SH-75: Warden's retry_analysis and view_analysis reach other users' projects

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:725`
- **State:** confirmed, TASK-360

view_analysis resolves its project through FindProjectByName/GetProject with no owner check. GetFailedProjects (2459), GetProjectStatusForRetry (2441) and RetryAnalysis (682) use all projects, while other tools beside them use GetVisibleProjects(session). A signed-in user can read another owner's analysis and errors, or reset their failed project. FindProjectByName also matches on containment, so asking for 'my-app-2' can show 'my-app' under the asked name.

### SH-76: Stopping the server cannot cancel a running pre-analysis or analysis

- **Where:** `DraCode.KoboldLair/Agents/WyrmPreAnalysisAgent.cs:144`
- **State:** confirmed, TASK-388

AnalyzeSpecificationAsync passes CancellationToken.None although RecommendAsync receives the stopping token. WyvernProcessingService passes no token to its analysis either. PeriodicBackgroundService.StopAsync waits for the work, so a model call longer than the 30 s shutdown budget uses it all up before the later flush of task files.

### SH-77: Requirements coverage can point at an unrelated task after the uncovered-requirements reply

- **Where:** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:973`
- **State:** confirmed, TASK-387

The whole reply's coverage is passed with every area. If the reply has areas A and B and B's new task 'ui-1' clashes with an existing 'ui-1', merging A first records the requirement as covered by the existing 'ui-1'. B's task then becomes 'ui-1-2', but the entry stands, so the coverage names the wrong task.

## kobold-execution

### SH-78: Moving to the next step restarts a step that is already finished

- **Where:** `DraCode.KoboldLair/Models/Agents/Kobold.RunHooks.cs:233`
- **State:** confirmed, TASK-391

The model marks step 2 completed (or skipped) before step 1, then marks step 1 completed. update_plan_step moves CurrentStepIndex by one, onto step 2; TrackStepChange calls StartCurrentStep, which calls step.Start() without checking the status. Step 2 goes from Completed back to InProgress, so the run does not end: the model is told step 2 is still open and the plan counts it as unfinished.

### SH-79: A parallel batch's step tracking starts on a sibling's step, so its reflect reminder and auto-completion are about the wrong step

- **Where:** `DraCode.KoboldLair/Models/Agents/Kobold.cs:1183`
- **State:** confirmed, TASK-402

RunPlanStepsAsync takes the current step from the whole plan (CurrentStepIndex, first open step) and never looks at the assigned steps. For a batch assigned only step 2 of a new plan, the hooks sit on step 1: every third turn it is told 'You've spent N iterations on step 1: <sibling's title>' and to mark it when complete. If the sibling writes step 1's files in the shared workspace, the batch's copy auto-completes step 1 and moves on to step 2; if step 2 was already completed it is set back to InProgress (previous finding).

### SH-80: A failed model call throws away the plan's progress, although the resume code expects the next retry to continue the step

- **Where:** `DraCode.KoboldLair/Models/Agents/Kobold.cs:1059`
- **State:** confirmed, TASK-391

Plan with 4 of 5 steps completed, then a model call fails (for example a rate limit outlasting the provider's retries). The verdict is Failed and UpdatePlanStatusAsync(success: false) calls MarkFailed. On the next run EnsurePlanAsync (line 785) ignores a Failed plan and has the planner make a new one from step 1. PlanResume.DropIfItBrokeTheResumeAsync states the opposite intent: the checkpoint is deleted 'so the next retry starts the step fresh'.

### SH-81: The resume message says one step too many was completed

- **Where:** `DraCode.KoboldLair/Models/Agents/PlanResume.cs:81`
- **State:** confirmed, TASK-391

The checkpoint's StepIndex is the 0-based index of the step to do next (KoboldPlanService saves plan.CurrentStepIndex). After step 1 of 5 it is 1, and the resumed run is told 'completed steps up to step 2 ... Continue from step 2 of 5 ... Do NOT redo already-completed steps', which contradicts itself and claims the open step is done.

### SH-82: A project task run without a plan ignores cancellation and never hears a person's decisions

- **Where:** `DraCode.KoboldLair/Models/Agents/Kobold.cs:700`
- **State:** confirmed, TASK-391

With planning off, or after EnsurePlanAsync threw something other than PlanningFailedException, Drake.cs line 1560 calls StartKoboldWorkAsync, which uses StartWorkingAsync. That method takes no token and passes CancellationToken.None, so a shutdown, a task cancel or the stuck-Kobold sweep does not stop the run; a run marked stuck can later set its status to Done. It also builds its own prompt without HumanAnswers, so answers Drake loaded for the task are dropped. RunWithoutPlanAsync handles both, but only runs reached through StartWorkingWithPlanAsync use it.

### SH-83: Parallel step batches work in the project's main workspace instead of the feature branch's worktree

- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs:1792`
- **State:** confirmed, TASK-355

Found while following calls out of the area. In ExecutionMode 'parallel' for a task with a feature branch, only the first Kobold's WorkingDirectory is redirected to the worktree (line 1436), and that Kobold is removed before the batches start. ExecuteStepBatchAsync summons new Kobolds, whose WorkingDirectory is ResolveWorkspacePath() (project workspace or imported source), and never redirects them, so their files are written outside the feature's worktree.

## server-hosting

### SH-84: /wyvern commands are not owner-scoped or permission-checked: any signed-in user can read every project and change global provider settings

- **Where:** `DraCode.KoboldLair.Server/Services/WebSocketCommandHandler.cs:49`
- **State:** confirmed, TASK-344

With JWT on, /wyvern only has RequireAuthorization. The caller is passed only to cancel_dragon_request. get_projects and get_hierarchy return ProjectService.GetAllProjects() for everyone, although REST answers 404 for another owner's project. configure_provider calls SetProviderForAgent with no manage_config check, and update_project_config* takes any project id.

### SH-85: Projects imported from projects.json are invisible until the server is restarted

- **Where:** `DraCode.KoboldLair.Server/Program.cs:997`
- **State:** confirmed, TASK-406

Line 997 resolves ProjectService, which builds the IProjectRepository singleton; SqlProjectRepository.InitializeAsync loads its in-memory cache then. The migration at line 1025 runs afterwards and writes through a different SqlProjectRepository (JsonToSqlMigration.CreateAsync). Nothing reloads the singleton's cache, so on the first start with a projects.json the running server lists none of the imported projects.

### SH-86: The projects.json import always writes to SQLite, even when another database is configured, and then marks itself done

- **Where:** `DraCode.KoboldLair.Server/Program.cs:1025`
- **State:** confirmed, TASK-406

With KoboldLair:Data:Provider=PostgreSQL or MongoDB and a projects.json present, JsonToSqlMigration.CreateAsync builds repositories from dbPath (the SQLite file) and ignores Provider. The configured database gets nothing, the .migrated marker is written, and later starts skip the import.

### SH-87: A provider master key written as ${KOBOLDLAIR_MASTER_KEY}, as the example file ships it, is used literally as the key

- **Where:** `DraCode.KoboldLair.Server/Program.cs:281`
- **State:** confirmed, TASK-367

ResolveProviderMasterKey returns the config value without expanding ${...}, unlike JwtAuthenticationConfiguration.ResolveSecret. appsettings.local.example.json line 20 sets MasterKey to "${KOBOLDLAIR_MASTER_KEY}". After copying it, the literal public text is non-null, so the environment variable is ignored and provider API keys are encrypted under a known passphrase.

### SH-88: Saving a named layout called "current" overwrites the person's current layout instead

- **Where:** `DraCode.KoboldLair.Server/Api/LayoutEndpoints.cs:58`
- **State:** confirmed, TASK-410

PUT /layouts/current is a literal route and wins over PUT /layouts/{name}. The web client's saveLayout sends whatever name was typed, so "current" returns 204, the client reports it as saved, the current layout is replaced and no named layout appears in the list.

### SH-89: The viewer role cannot read anything under the core /api/v1 routes

- **Where:** `DraCode.KoboldLair.Server/Api/ResourceEndpoints.cs:53`
- **State:** confirmed, TASK-370

KoboldLairPermissionChecker gives viewer only view_all, while every read route here requires view_own and the permission filter accepts only that exact permission or *. A token minted for role viewer gets 403 on GET /projects, /whoami, /projects/{id} and so on, though the handlers mean view_all to see everything.

### SH-90: REST deletes a feature in any status, while Dragon's delete_feature allows Draft only

- **Where:** `DraCode.KoboldLair.Server/Api/ResourceEndpoints.cs:300`
- **State:** confirmed, TASK-386

DELETE /projects/{id}/features/{featureId} on a feature already assigned to Wyvern or in progress removes it from the sidecar with 204, while its tasks and branch remain. DeleteFeatureTool.cs line 89 refuses the same feature.

### SH-91: A plain HTTP request to /wyvern, /dragon or /kobold probably answers 500, not the 404 the comment promises

- **Where:** `DraCode.KoboldLair.Server/Program.cs:1269`
- **State:** confirmed, TASK-410

Not run; reasoned from code. For a non-WebSocket request Birko's WebSocketMiddleware calls next, which is the end of the endpoint's own pipeline. The endpoint is still set on the context, and ASP.NET Core's ApplicationBuilder throws "The request reached the end of the pipeline without executing the endpoint" in that case. No test covers an authenticated or sign-in-off plain GET.

## question-chain

### SH-92: A quote made only of dots, quotation marks or spaces passes the 'quote is in the sources' check

- **Where:** `DraCode.KoboldLair/Services/QuotedAnswerLevel.cs:59`
- **State:** confirmed, TASK-392

QuotedAnswerAgent rejects only a whitespace quote. If the model replies {"answer":"SQLite","quote":"..."}, Normalize trims '.', quotes and spaces, leaving an empty string. Contains("") is always true, so an unsourced answer is accepted and recorded as if quoted from the specification.

### SH-93: Overturning an agent's answer brings a cancelled task back to the queue

- **Where:** `DraCode.KoboldLair/Orchestrators/DecisionParking.cs:391`
- **State:** confirmed, TASK-393

State: an agent answered a task's question (awaiting review), then the task was cancelled. The person overturns the answer: the task is not running, not parked and its status is not Unassigned, so Cancelled is overwritten with Unassigned and the task is picked up again. Drake.CancelTaskAsync says a cancelled task is never picked up again. DrakeFactory.ReopenTaskWithoutDrakeAsync has the same gap when no Drake holds the task.

### SH-94: A task cancelled while its ask_human question is climbing the chain can be parked again, which overwrites the cancel

- **Where:** `DraCode.KoboldLair/Orchestrators/DecisionParking.cs:372`
- **State:** confirmed, TASK-393

Drake.cs:827 drops the tool's cancellation token (kobold.OnAskHuman = (question, _) => AskHumanAsync(...)) and QuestionChain.AskAsync is called without one, so the level model calls go on after CancelTaskAsync has cancelled the run and set Cancelled. When no level answers, ParkTaskLockedAsync refuses only an already parked task (line 68), so it stores an open decision, sets AwaitingHumanDecision over Cancelled and raises a card. Answering that card then queues the task.

### SH-95: When Dragon's model call fails, the person is still told the specification does not cover the question

- **Where:** `DraCode.KoboldLair/Services/QuestionChain.cs:107`
- **State:** confirmed, TASK-392

State: Dragon's provider is down, unconfigured or returns an unusable reply. The level throws or returns null, and NoteForPerson is still called; DragonLevel always returns DefineNote. The card says 'The specification does not cover this, so your answer defines it.' although nothing was checked, and the answer is then appended under '## Definitions' even when the specification already settles the point.

## specification-and-features

### SH-96: A damaged features sidecar is overwritten with an empty one by a mere load, so all features and decisions are lost

- **Where:** `DraCode.KoboldLair/Services/SpecificationService.cs:152`
- **State:** confirmed, TASK-343

PersistFeaturesAsync writes specification.features.json with File.WriteAllTextAsync (not swapped in), so a kill mid-save can leave a cut-off file. On the next LoadByNameAsync (e.g. GET /projects/{id}/specification), LoadFeaturesAsync swallows the parse error (features empty, version 1), ReadStoredId returns null for the same reason, and EnsureIdAsync persists a new sidecar with a new id and no features over the damaged file, with no log line. The same can happen when an ungated GET reads while another request is writing the sidecar.

### SH-97: Dragon's manage_specification list, load and update are not limited to the caller's own projects

- **Where:** `DraCode.KoboldLair/Agents/Tools/SpecificationManagementTool.cs:114`
- **State:** confirmed, TASK-360

With sign-in on, a non-admin user asks Dragon to list or load specifications. ListSpecifications lists every folder under the projects path; LoadSpecificationAsync (line 171) and UpdateSpecificationAsync (line 366) open {projectsPath}/{sanitized name}/specification.md with no owner check, and OnProjectLoadedAsync does not check one either. Another user's specification is shown and can be overwritten, while REST answers 404 for the same project.

### SH-98: A project name of '..', or one made only of invalid characters, resolves outside its own folder

- **Where:** `DraCode.KoboldLair/Services/SpecificationService.cs:191`
- **State:** confirmed, TASK-363

SanitizeProjectName('..') returns '..' and SanitizeProjectName('///') returns ''. POST /api/v1/projects only refuses a blank name, so CreateProjectFolderAsync and SaveContentAsync use the parent of the projects path (or the projects path itself): git init runs there and specification.md is written there. SpecificationManagementTool.cs:225 has the same rule.

### SH-99: Draft features are analysed and assigned although the tools say only Ready ones are

- **Where:** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:671`
- **State:** confirmed, TASK-381

manage_feature and process_features tell the person that a Draft feature is not processed until promoted (FeatureManagementTool.cs:183, ProcessFeaturesTool.cs:101). Wyvern.AnalyzeProjectAsync (line 671) and GetNewFeaturesAsync (line 259) take Ready or Draft features, so a Draft feature present when any analysis runs is put in the prompt and planned.

### SH-100: A feature deletion is recorded with the feature's name as its id

- **Where:** `DraCode.KoboldLair/Agents/Tools/DeleteFeatureTool.cs:111`
- **State:** confirmed, TASK-386

RecordFeatureRemovedAsync(specId, featureName, featureName, ...) fills featureId with the typed name, so the event cannot be matched to the FeatureAdded event. GatherHistoryAsync links histories by feature id: once a gathered history holds the key 'feature:Login', any other project's history that also deleted a feature named 'Login' is joined and copied in.

### SH-101: The content hash is left empty when Dragon creates a specification

- **Where:** `DraCode.KoboldLair/Agents/Tools/SpecificationManagementTool.cs:271`
- **State:** confirmed, TASK-386

CreateSpecificationAsync never sets ContentHash, so the sidecar stores "", GET specification returns contentHash "", and the first SpecificationUpdated event has an empty previousContentHash although the created event carries the real hash. SaveContentAsync sets it at line 371 of SpecificationService.cs.

### SH-102: The specification and feature validators are registered but never applied

- **Where:** `DraCode.KoboldLair/Agents/SubAgents/SageAgent.cs:67`
- **State:** confirmed, TASK-386

SageAgent builds SpecificationManagementTool without specificationValidator, the only consumer of IValidator<Specification>, and nothing takes IValidator<Feature>. Creating a specification with an empty name or a 4-character text, or a feature with an empty name, is accepted although Program.cs:263-264 registers rules against it.

### SH-103: Features are listed in alphabetical, not real, priority order

- **Where:** `DraCode.KoboldLair/Agents/Tools/ProcessFeaturesTool.cs:89`
- **State:** confirmed, TASK-386

Priority is a string and is sorted with OrderBy(f => f.Priority): critical, high, low, medium. Low features come before medium ones. FeatureManagementTool.cs:354 does the same.

### SH-104: update_spec promises analysis within 60 seconds for a project that will not be analysed

- **Where:** `DraCode.KoboldLair/Agents/Tools/ProcessFeaturesTool.cs:229`
- **State:** confirmed, TASK-385

For a project still in Prototype (not approved) with one Ready feature, MarkSpecificationModified changes nothing because it only acts on Analyzed, InProgress and Completed, yet the reply says the Ready features will be processed by Wyvern within the next 60 seconds.

### SH-105: Features added or removed over REST are missing from the specification's history

- **Where:** `DraCode.KoboldLair.Server/Api/ResourceEndpoints.cs:281`
- **State:** confirmed, TASK-386

POST and DELETE /projects/{id}/features save through PersistFeaturesAsync and record no FeatureAdded or FeatureRemoved event, while the same change through manage_feature or delete_feature does. The REST delete also removes a feature in any status, where the chat tool refuses all but Draft.

## escalation-and-decision-gate

### SH-106: PATCH decision-gate silently clears the two approval settings

- **Where:** `DraCode.KoboldLair.Server/Api/DecisionGateEndpoints.cs:81`
- **State:** confirmed, TASK-356

Copy() omits PlanRevisionApproval and TaskRefinementApproval, and SetDecisionGateAsync replaces the whole stored policy. A project with planRevisionApproval=true that gets PATCH {"maxQuestionsPerTask":5} loses planRevisionApproval, though a setting left out should stay. The chat tool's own Copy includes both. The spec states the current behaviour.

### SH-107: 'Handle it automatically' (or a timeout) on a parked NeedsSplit / TaskInfeasible / MissingDependency escalation never applies the refinement

- **Where:** `DraCode.KoboldLair/Orchestrators/EscalationRouter.Refinement.cs:33`
- **State:** confirmed, TASK-353

DecisionParking.RunAutomaticRouteAsync calls HandleEscalationAsync(alert, AutoResolve) while the task is still parked. After asking Wyvern, RefineEscalatedTaskAsync returns 'no change - the task became ... meanwhile' whenever IsParked(task.Status), without checking disposition (ReassignEscalatedTaskAsync does check it). The model call is spent, nothing changes, and the task is requeued as it was. The existing test for this answer only covers WrongAgentType.

### SH-108: PATCH with a non-number for a numeric setting throws instead of answering 400

- **Where:** `DraCode.KoboldLair.Server/Api/DecisionGateEndpoints.cs:116`
- **State:** confirmed, TASK-410

JsonElement.TryGetInt32 throws InvalidOperationException when the value is not a JSON number. {"maxQuestionsPerTask":"5"} or {"personDecidesBelowConfidence":true} therefore escapes Apply(), and the endpoint catches only JsonException around the body parse, so the caller gets a server error. Same at lines 128 and 134. From reading, not run.

### SH-109: The attempt budget does not stop a parked escalation that is answered 'Handle it automatically' or times out

- **Where:** `DraCode.KoboldLair/Orchestrators/EscalationRouter.Attempts.cs:52`
- **State:** confirmed, TASK-393

Task at 8 automatic attempts, gate sends its escalation to a person, the card times out. SettleEscalationAsync calls GiveUpAttemptsAsync, which returns without a card because the task is still parked; the caller then unparks it to Unassigned and it reruns. With a decision timeout set this can repeat without limit, while the escalation records 'the task went to a person'.

### SH-110: A plan revision applied from a proposal card that timed out is not counted as an automatic attempt

- **Where:** `DraCode.KoboldLair/Orchestrators/EscalationRouter.Proposals.cs:156`
- **State:** confirmed, TASK-393

The direct WrongApproach route calls CountAttempt, but ApplyProposalAsync's plan-revision branch does not. With planRevisionApproval on and a decision timeout set, each unanswered revision is applied automatically and AutomaticAttempts never grows, so MaxAutomaticAttempts is never reached through revisions.

### SH-111: Stall detection counts reflections made before the plan was revised

- **Where:** `DraCode.KoboldLair/Agents/Tools/ReflectionTool.cs:184`
- **State:** confirmed, TASK-389

A revision keeps plan.Reflections, and CurrentStepIndex usually stays the same. Reflections 40,40,40 on step 3 escalate and the plan is revised; the next run's first reflection on the new step 3 at 10% gives the window 40,40,10, last <= first, so it escalates 'stalled' again at once and uses another automatic attempt.

### SH-112: The monitor's stuck-loop check never sees file writes

- **Where:** `DraCode.KoboldLair.Server/Services/ReasoningMonitorService.cs:99`
- **State:** confirmed, TASK-411

It counts identical ExecutionLog messages containing 'write_file' or 'created', but no AddLogEntry call in DraCode.KoboldLair, the server or Birko.AI* logs a file write (entries are step, plan, question and session messages). A Kobold rewriting one file many times raises no alert; only repeated text that happens to contain 'created' would match.

### SH-113: A task that no agent type could take is failed as a transient error, so recovery can retry it

- **Where:** `DraCode.KoboldLair/Orchestrators/EscalationRouter.Reassignment.cs:109`
- **State:** confirmed, TASK-393

UpdateTaskWithWalAsync is called without a category, so ErrorClassifier.Classify judges the text 'No agent type could take this task: ...', which matches no pattern unless the quoted summary does, and returns Transient with a retry in 1 minute. The task would rerun as the same type that escalated, beside the fix task just asked for.

## model-providers

### SH-114: Any signed-in user can change the global provider of Dragon, Wyrm, Wyvern and Kobold: the /wyvern command configure_provider has no manage_config check, while the REST route for the same change requires it

- **Where:** `DraCode.KoboldLair.Server/Services/CommandHandlers/ProviderCommandHandler.cs:51`
- **State:** confirmed, TASK-344

The /wyvern endpoint only has RequireAuthorization (Program.cs), WyrmService and WebSocketCommandHandler.Map check no permission, and ConfigureProviderAsync calls SetProviderForAgent directly. A caller with role 'user' sends configure_provider {agentType:'dragon', providerName:'x'} and the server-wide assignment changes. Keeper's user_settings tool in DragonService.cs line 783 is wired without an admin check too.

### SH-115: Two providers whose names differ only in case break every reload and the next server start

- **Where:** `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:602`
- **State:** confirmed, TASK-382

The store lookup by name is an exact match (case-sensitive on SQLite), so POST /providers with 'OpenAI' while 'openai' exists creates a second row. ReloadCacheAsync then builds ToDictionary(e => e.Name, OrdinalIgnoreCase), which throws on the duplicate key: the POST answers 500 after the row is stored, and InitializeAsync throws at the next start.

### SH-116: Saving a provider in web Settings wipes its extra configuration, and an Azure OpenAI endpoint cannot be kept

- **Where:** `DraCode.KoboldLair.Server/Api/ProvidersEndpoints.cs:201`
- **State:** confirmed, TASK-382

UpsertAsync stores only dto.Configuration plus baseUrl. The provider view never returns configuration, and the client's form (providers-page.ts mapFromForm) never sends it. Editing any field of an imported provider with contextWindow, deepThinking, endpoint or deployment drops them. For type azureopenai the factory reads 'endpoint' and 'deployment', not 'baseUrl', so after an edit in Settings its calls have no endpoint.

### SH-117: A Kobold type override with a provider but no model gets the global Kobold model, which belongs to another provider

- **Where:** `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:229`
- **State:** confirmed, TASK-383

Kobold role = openai with gpt-4o; csharp override = claude with model null, documented as 'null = use provider default'. modelOverride = agentTypeSetting?.Model ?? _userSettings.KoboldModel, so csharp Kobolds call claude with model gpt-4o.

### SH-118: user_settings set_provider with 'default' never clears a role's provider, though the tool's schema offers it

- **Where:** `DraCode.KoboldLair/Agents/Tools/UserSettingsTool.cs:159`
- **State:** confirmed, TASK-383

It passes an empty provider name to SetProviderForAgent, which looks up a provider named '' and throws ArgumentException. The reply is "Error setting provider: Provider '' not found" and the assignment stays.

### SH-119: user_settings cannot select a provider whose configured name has upper-case letters

- **Where:** `DraCode.KoboldLair/Agents/Tools/UserSettingsTool.cs:74`
- **State:** confirmed, TASK-383

The provider argument is lower-cased, while SetProviderForAgent and SetProviderForKoboldAgentType compare p.Name == name exactly. A provider named 'Lan2' always answers "Provider 'lan2' not found".

### SH-120: user_settings says it cleared a Kobold type override when it stored a model-only override

- **Where:** `DraCode.KoboldLair/Agents/Tools/UserSettingsTool.cs:192`
- **State:** confirmed, TASK-383

Input {action:'set_kobold_type', agent_type:'csharp', model:'gpt-4o'} with no provider: SetProviderForKoboldAgentType(csharp, null, 'gpt-4o') saves the override, but the reply is "Cleared Kobold provider override for 'csharp'" because provider is null.

### SH-121: A stored API key that no configured master reads makes validation and provider listing fail with an unhandled error

- **Where:** `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:468`
- **State:** confirmed, TASK-382

After a master change without PreviousMasterKeys the key is left as it is at startup. ValidateProvider then calls ResolveApiKey, which throws CryptographicException. In ProvidersEndpoints.ValidateAsync the call at line 232 is outside the try, so POST /validate answers a server error instead of valid:false, and get_providers on /wyvern fails for every provider because of the one.

### SH-122: The import into the database drops KoboldLair:DefaultProvider, so agents without an explicit assignment stop working after a master key is first set

- **Where:** `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:640`
- **State:** confirmed, TASK-382

ImportLegacyConfigAsync writes providers, models and user settings, never the __default__ row. EffectiveDefault() is then '' and GetProviderSettingsForAgent('dragon') throws InvalidOperationException until an admin sets a default, while LogConfiguration (line 109) still logs the appsettings default as the one in use.

### SH-123: The Z.AI key is read from ZAI_API_KEY, while the documentation says ZHIPU_API_KEY

- **Where:** `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:836`
- **State:** confirmed, TASK-382

README.md, CLAUDE.md and docs/setup-guides/PROVIDER_SETUP.md tell the operator to set ZHIPU_API_KEY for type 'zai'. Followed as written, no key is found, in the mode without a database or on import, and the provider reports 'Set environment variable: ZAI_API_KEY'.

### SH-124: Disabling a provider does not stop agents already assigned to it, or using it as the default

- **Where:** `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:368`
- **State:** confirmed, TASK-382

ResolveConfiguredProvider and GetProviderSettingsByName match by name only and never check IsEnabled. With Wyvern assigned to openai, setting openai to enabled=false still returns openai's settings and key for the next Wyvern.

## verify-gate

### SH-125: A feature task finished without a live Kobold (orphan recovery, or the end of a parallel run) has its acceptance check run on the project's main workspace, not its feature worktree

- **Where:** `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:43`
- **State:** confirmed, TASK-355

CompleteOrphanedTaskAsync calls PassesAcceptanceAsync(task, null, worktreePath). With a null Kobold the workspace is ResolveWorkspacePath() (<project>/workspace) and worktreePath is used only for the commit. The Kobold wrote its files in <worktree>/workspace, so target files read as missing and the finished task is reopened or escalated. WriteHandoffNoteAsync (TaskCompletionPipeline.cs:537) picks its folder the same way.

### SH-126: Critical verification steps for a feature task run in the worktree root instead of the code folder

- **Where:** `DraCode.KoboldLair/Orchestrators/TaskCompletionPipeline.cs:271`
- **State:** confirmed, TASK-357

workspacePath = worktreePath ?? the Kobold's working directory. ExecuteTaskAsync points the Kobold at <worktree>/workspace, but the step starts in <worktree>. `dotnet build` there finds no project and exits 1, so good work is reopened; `npx tsc --noEmit` finds no tsconfig.json in the root and is silently skipped. A task with no feature runs its steps in workspace/ as documented.

### SH-127: A fix task does not carry the failed task's FeatureId, so it runs outside the feature's worktree

- **Where:** `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:324`
- **State:** confirmed, TASK-371

FileFixTaskAsync sets FixesTaskId, FixKind and ProjectId only; nothing in the code sets FeatureId on a fix task later. SetupFeatureBranchWorktreeAsync then finds no branch (its text match against the analysis does not normally match a '[fix-...] Fix what made ...' text), so the fix works and commits in the main workspace, where the unmerged feature files are absent. An advisory fix task for a feature task then fails its own target-file check ('Target file X is missing') although the task it tidies is Done.

### SH-128: CommitFailed is never cleared after a later commit succeeds

- **Where:** `DraCode.KoboldLair/Orchestrators/TaskCompletionPipeline.cs:328`
- **State:** confirmed, TASK-394

The flag is set to true at lines 357, 368 and 378 and no code sets it back to false. A task that failed once with 'no diff' or a git error, was retried and then committed stays flagged: the task views still report a failed commit, and WorktreeManager.ReleaseWorktreeAsync (line 146) keeps its worktree on the ground that its commit failed.

### SH-129: A rerun with nothing left to change is failed as 'no diff', although its fix task already did the work

- **Where:** `DraCode.KoboldLair/Orchestrators/TaskCompletionPipeline.cs:350`
- **State:** confirmed, TASK-394

A task's work is committed when it is escalated; the person answers 'Handle it automatically', the fix task commits the fix, and ReopenFixedTasks reruns the task. If its Kobold correctly finds nothing to change, every check passes, CommitChangesAsync returns NoChanges with a live Kobold, and the task is demoted from Done to Failed.

### SH-130: The configured MaxAcceptanceReopens is ignored for failed verification steps when the acceptance check is off

- **Where:** `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:202`
- **State:** confirmed, TASK-404

The limit is read from _drake.Acceptance, which is null when TaskAcceptanceEnabled is false and the lifecycle layer is off, and falls back to a new VerificationConfiguration (2). Verification steps reopen tasks in that state too, so MaxAcceptanceReopens = 5 still stops after 2. ApplyReviewAsync line 433 has the same fallback.

### SH-131: A fix task of kind 'acceptance', 'failure' or 'monitor-*' can file another fix task for its own comment findings

- **Where:** `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:176`
- **State:** confirmed, TASK-404

The guard only stops tasks whose FixKind is 'advisory', and those skip the checkers and so never have advisory findings. A 'failure' fix task that passes with a comment finding gets an advisory fix task filed for it. The method's own comment and CLAUDE.md say a fix task's advisory findings are only logged so fixes never chain.

### SH-132: A task approved by a person never gets a handoff note

- **Where:** `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:447`
- **State:** confirmed, TASK-404

ApplyReviewAsync sets Done without WriteHandoffNoteAsync, and the earlier ParkForReviewAsync / EscalateAcceptanceAsync commit does not write one either. Tasks depending on an approved task get no note, while CLAUDE.md says every Done task has one written before its commit.

### SH-133: The exports check's fallback to a task's committed files never finds them in a new project

- **Where:** `DraCode.KoboldLair/Services/TaskAcceptanceService.cs:147`
- **State:** confirmed, TASK-404

OutputFiles comes from git diff-tree, so its paths are relative to the repository root ('workspace/src/a.ts'), but they are joined to the workspace path, giving '<project>/workspace/workspace/src/a.ts'. For a rerun task naming no target file, the result is always 'No file to check the exports in'.

### SH-134: A review answer starting with 'Rejected' loses only 'Reject', leaving a garbled note

- **Where:** `DraCode.KoboldLair/Models/Tasks/AcceptanceReview.cs:25`
- **State:** confirmed, TASK-404

The answer 'Rejected: the list crashes' gives Note() = 'ed: the list crashes', so the reopened task is told 'A person rejected the finished work: ed: the list crashes'.

## kobold-runs

### SH-135: A project-mode run never checks that the caller owns the project, and needs only view_own

- **Where:** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:369`
- **State:** confirmed, TASK-346

ProjectRunModeHandler.StartAsync receives the caller but never reads it; EnsureRunnable checks only ids, existence and execution state. User B posts { mode: project, projectId: <A's project>, taskId } to POST /api/v1/runs (RunsEndpoints.cs:72 requires ViewOwn, not execute_agents) or /kobold, and a Kobold runs in and commits to A's repository. The 400 messages also reveal the other project's name, although GET /runs?projectId= answers 404 for it.

### SH-136: A project run whose planning fails never ends: it stays pending and its watchers hang

- **Where:** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:410`
- **State:** confirmed, TASK-384

In Drake.ExecuteTaskAsync a PlanningFailedException calls kobold.FailPlanning and the Kobold never starts, so no RunStarted or terminal event and no CompleteRun is published. ExecuteTaskAsync still returns a non-null (messages, kobold), so the handler's 'result is null' branch does not fire. The registry record stays Pending until a restart (never pruned), and the WebSocket and SSE streams never get a closing frame.

### SH-137: With Planning:ExecutionMode "parallel", a project run's id gets no events and the run stays pending

- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs:1428`
- **State:** confirmed, TASK-384

The run id is assigned only to the initial Kobold, which is removed at line 1531 before it starts. ExecuteStepBatchAsync (line 1782) summons new Kobolds without AssignRunId, so each batch publishes under a fresh id (registered as separate pipeline runs). ExecuteTaskAsync returns non-null at line 1545, so nothing completes the caller's run id.

### SH-138: Starting a project run resets the area's running tasks to Unassigned, so a task already running can be run twice

- **Where:** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:387`
- **State:** confirmed, TASK-384

The handler creates a second Drake for the area with an empty _taskToKoboldMap and calls ReloadTasksFromFileAsync, which runs RecoverOrphanedTasksAsync (Drake.cs:2587). That treats every Working/NotInitialized task not in this Drake's own map as orphaned, counts an automatic attempt, sets it to Unassigned and saves the file. With task T running under the pipeline's Drake, POSTing a run of T is accepted as ready instead of refused as 'already running'. The same happens the other way: the pipeline Drake's next 30 s reload resets a task that a direct run is working on.

### SH-139: An ad-hoc run reads completed before its work is committed, and loses the work if staging fails

- **Where:** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:154`
- **State:** confirmed, TASK-384

StartWorkingWithPlanAsync publishes the terminal event in its finally, and only then are StageAllAsync and CommitChangesAsync called. A client that merges kobold/adhoc-<id> on kobold_complete can find no commit. If StageAllAsync throws (git add -A fails, e.g. index.lock), the catch force-removes the worktree and force-deletes the branch, while the run stays completed/Done because the later RunErrorEvent is ignored.

### SH-140: Agent type detection ignores every file when the folder's own path contains bin, obj, dist or node_modules

- **Where:** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:310`
- **State:** confirmed, TASK-384

IsIgnoredPath tests the absolute path, not the path inside cwd. For cwd /srv/bin/app full of .cs files every path contains '/bin/', so DetectAgentType returns null and the run uses the 'coding' agent instead of 'csharp'.

### SH-141: An unreadable subfolder fails an ad-hoc run instead of falling back to the coding agent

- **Where:** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:277`
- **State:** confirmed, TASK-384

Directory.EnumerateFiles is lazy, and the enumeration happens in DetectAgentTypeFromExtensions, outside the try/catch at lines 268-276. With no agentType given and a subfolder the server user cannot open, UnauthorizedAccessException escapes DetectAgentType and the run ends failed, though the catch intends null (then 'coding').

### SH-142: Kobolds of ad-hoc runs are never removed from the Kobold factory

- **Where:** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:144`
- **State:** confirmed, TASK-384

CreateKobold adds the Kobold to KoboldFactory._kobolds; RunAdhocAsync never calls RemoveKobold. Drake sweeps only its own Kobolds and CleanupDoneKobolds has no caller, so each ad-hoc run leaves its Kobold in memory and in the factory's totals until a restart.

### SH-143: Direct runs ignore Iterations:MaxKoboldIterations and use 30

- **Where:** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:409`
- **State:** confirmed, TASK-384

The handler calls ExecuteTaskAsync without maxIterations (default 30), and the ad-hoc path at line 152 calls StartWorkingWithPlanAsync with its default 30. The pipeline passes the configured value (default 100, DrakeExecutionService.cs:398). The same task with a two-step plan therefore gets 30 turns when started directly and 100 when the pipeline starts it, whatever is configured.

## sign-in-and-access

### SH-144: Logging out on one tab or device can end all of the person's sessions

- **Where:** `DraCode.KoboldLair.Server/Auth/FederatedSessions.cs:85`
- **State:** confirmed, TASK-401

RevokeAsync only marks the refresh token revoked. If another tab or a timer still holds that token and posts it to /auth/refresh, Birko's reuse detection (TokenEndpointHandler.HandleRefreshTokenAsync, record.Revoked) calls RevokeFamilyAsync, which revokes every session of that person on every device. Birko's RevokeRefreshTokenAsync deletes the record to avoid this, but DraCode does not call it.

### SH-145: Configured default roles are added to the built-in `user` role instead of replacing it

- **Where:** `DraCode.KoboldLair.Server/Auth/GitHubFederationConfiguration.cs:45`
- **State:** confirmed, TASK-366

DefaultRoles is initialised to ["user"], and the configuration binder appends to an existing list (checked with the .NET 9 binder: DefaultRoles:0=viewer binds to user,viewer). An operator who sets only `viewer` still gives everyone manage_projects and execute_agents. The shipped setting ["user"] should therefore bind to user,user, so the roles would be listed twice.

### SH-146: A caller with the read-only `viewer` role can revoke anyone's API key

- **Where:** `DraCode.KoboldLair.Server/Api/KeysEndpoints.cs:100`
- **State:** confirmed, TASK-365

The revoke route has no RequirePermission, and its owner check passes for view_all, which is all that `viewer` grants. POST /api/v1/keys/{id}/revoke by such a caller disables another person's key.

### SH-147: The `viewer` role alone cannot read almost anything over REST, yet counts as an admin on WebSockets

- **Where:** `DraCode.KoboldLair.Server/Auth/KoboldLairPermissionChecker.cs:21`
- **State:** confirmed, TASK-370

`viewer` grants only view_all, while the REST read routes require view_own (whoami, projects, notifications, stats), and PermissionEndpointFilter does not let view_all stand in for it, so they answer 403. WebSocketCaller.From line 22 turns the same view_all into IsAdmin = true on /dragon, /wyvern and /kobold, which require only an authenticated caller.

### SH-148: A failure to record a new key's owner leaves an enabled client behind and its name taken

- **Where:** `DraCode.KoboldLair.Server/Api/KeysEndpoints.cs:85`
- **State:** confirmed, TASK-365

The OAuth client is created at line 73, then registry.AddAsync can throw (a database error). Nothing removes the client: the secret is lost, the client is in no list and cannot be revoked through /keys, and a retry with the same name gets 409 because OAuthClientNames finds it. The /register route removes the client in the same case.

### SH-149: An API key can create further keys that survive its revocation and are hidden from the person

- **Where:** `DraCode.KoboldLair.Server/Api/KeysEndpoints.cs:47`
- **State:** confirmed, TASK-365

POST /keys checks only that the caller has a subject. A token acting as service:ci can create key ci2, owned by service:ci. When the person revokes ci, ci2 keeps working, and their GET /keys does not list it. Only a view_all caller using scope=all sees it.

### SH-150: POST /register does not check the client name, so two service accounts can share one identity

- **Where:** `DraCode.KoboldLair.Server/Program.cs:1240`
- **State:** confirmed, TASK-365

The uniqueness check (TASK-194) runs only in POST /keys. With dynamic registration on, an admin who registers a client_credentials client named like an existing key gets tokens with the same subject service:<name> (ServiceAccounts.ShapeToken), and so access to that key's projects.

### SH-151: A GitHub API failure after the code exchange is not handled by the callback

- **Where:** `DraCode.KoboldLair.Server/Auth/GitHubAuthEndpoints.cs:94`
- **State:** confirmed, TASK-401

FederateAsync calls GitHub's GET /user, which throws OAuthException on a non-success status (for example a rate limit or 503) and HttpRequestException when GitHub cannot be reached. Only FederationDeniedException is caught there, so the person gets an unhandled 500 rather than an error like code_exchange_failed.

### SH-152: Authentication:Jwt:ExpirationMinutes and RefreshExpirationDays have no effect on issued tokens

- **Where:** `DraCode.KoboldLair.Server/Auth/JwtAuthenticationConfiguration.cs:33`
- **State:** confirmed, TASK-401

Tokens are issued by the OAuth server, whose TokenEndpointHandler uses Authentication:OAuth:AccessTokenLifetimeSeconds and RefreshTokenLifetimeSeconds. With ExpirationMinutes=15, access tokens still last 60 minutes, and refresh tokens last 14 days, not the 7 days RefreshExpirationDays states.

### SH-153: Taking an account off the GitHub allowlist does not stop a session it already has

- **Where:** `DraCode.KoboldLair.Server/Auth/FederatedSessions.cs:60`
- **State:** confirmed, TASK-366

RefreshAsync checks neither the allowlist nor the current roles, and each refresh issues a new 14-day token. An account removed from AllowedGitHubIds keeps its old permissions for as long as its client keeps refreshing, also after a restart.

### SH-154: The authorization code flow can never complete, because nothing records consent

- **Where:** `DraCode.KoboldLair.Server/Program.cs:1240`
- **State:** dropped. True as described, but a recorded decision, not a defect: TASK-030's resolved scope decision 1 says /authorize is mapped but not end-to-end, with the consent UI deferred to a later web task, and docs/specs/sign-in-and-access.md (Authorization endpoint reports consent) states that no endpoint records consent. OAuth is off by default and no DraCode client uses this flow. If the flow is wanted, it is a missing feature to file as such.

/authorize returns a code only when a stored consent covers the scope. The only code that stores one is AuthorizationEndpointHandler.HandleConsentAsync, which no route calls (in DraCode only a test does). Every first request answers requires_consent: true, with no way to grant it.

### SH-155: An approved device code can be redeemed repeatedly until it expires

- **Where:** `Birko.Framework/Birko.Security.OAuth.Server/Endpoints/Token/TokenEndpointHandler.cs:368`
- **State:** confirmed, TASK-348

The Authorized branch issues a token pair without consuming or marking the record. Polling /token again with the same device_code at least 5 seconds later returns another access and refresh token pair, for up to 600 seconds after the code was issued.

### SH-156: Approving a device code can give the client more permissions than the approver has

- **Where:** `Birko.Framework/Birko.Security.OAuth.Server/Endpoints/DeviceAuthorization/DeviceAuthorizationHandler.cs:87`
- **State:** confirmed, TASK-348

The device token's scope is narrowed only to the client's allowed scopes (line 51), and approval records only the user id. If an admin registered a device client allowing manage_config or view_all, any person with the role `user` who approves a code gets a token carrying those permissions. DraCode enforces only the token's scope.

## data-storage

### SH-157: The projects.json move always writes to the SQLite file, never to the configured database

- **Where:** `DraCode.KoboldLair/Data/Migrations/JsonToSqlMigration.cs:48`
- **State:** confirmed, TASK-406

CreateAsync builds dbPath from SqLitePath/ProjectsPath and opens SqlProjectRepository/SqlTaskRepository on it, ignoring Provider and ConnectionString. With Provider=PostgreSQL or MongoDB (or SQLite with a ConnectionString naming another file) and a projects.json present, the projects go into {ProjectsPath}/koboldlair.db, the .migrated marker is written, and the database in use never gets them.

### SH-158: Projects moved from projects.json are not visible until the next restart

- **Where:** `DraCode.KoboldLair.Server/Program.cs:1025`
- **State:** confirmed, TASK-406

Program.cs line 997 resolves ProjectService, hence the singleton IProjectRepository, whose InitializeAsync loads its in-memory cache (empty) before the move runs. The move writes through a second SqlProjectRepository instance (JsonToSqlMigration.cs:52), and nothing reloads the first one's cache (_cacheLoaded stays true). On the first start after an upgrade GetAll/GetById return no migrated project, although the log says the migration completed.

### SH-159: A failed projects.json move is still marked as done and never retried

- **Where:** `DraCode.KoboldLair.Server/Program.cs:1038`
- **State:** confirmed, TASK-406

MigrateAsync catches every error into result.Errors and returns, and Program.cs then writes the .migrated marker without checking result.Success. With an unparsable projects.json, or a database write that fails for one project, the marker reads '0 projects, 0 tasks' (or a partial count). After the file is repaired, later starts skip it and those projects stay missing.

### SH-160: Moving a project resets its creation time to the time of the move

- **Where:** `DraCode.KoboldLair/Data/Migrations/JsonToSqlMigration.cs:126`
- **State:** confirmed, TASK-406

The move calls SqlProjectRepository.AddAsync, which sets Timestamps.CreatedAt = DateTime.UtcNow (SqlProjectRepository.cs:94). A project with createdAt 2026-02-04 in projects.json is stored with the migration's time; the original date is lost.

### SH-161: On PostgreSQL a project whose name is longer than 36 characters cannot be assigned a Wyvern

- **Where:** `DraCode.KoboldLair/Data/Entities/ProjectEntity.cs:66`
- **State:** confirmed, TASK-403

WyvernId is [MaxLengthField(36)], which becomes VARCHAR(36) on PostgreSQL, but ProjectService.AssignWyvernAsync (ProjectService.cs:512) stores the project's name in it (Name allows 255). With a 40-character name, Update should be refused with 'value too long'; the catch block updates the project again with the same WyvernId still set, so that write should fail too and the stored status never changes. SQLite does not enforce the length. Traced in code, not run.

## usage-and-budgets

### SH-162: view_cost_report 'budget' says no budgets are configured when they are, as long as spend is below the warning threshold

- **Where:** `DraCode.KoboldLair/Agents/Tools/ViewCostReportTool.cs:143`
- **State:** confirmed, TASK-399

CostTrackingService.CheckBudgetAsync returns BudgetStatus(true,false,0,0,"none") both when no budget is set and when every budget is below its warning threshold. With DailyBudgetUsd=10 and $1 spent today, the tool answers "No budget limits configured." and tells the person to configure them. It also names only appsettings.json, although budgets can be saved in Settings, and never mentions a configured project budget.

### SH-163: view_cost_report 'project' promises 'Project ID or name' but matches only by id

- **Where:** `DraCode.KoboldLair/Agents/Tools/ViewCostReportTool.cs:123`
- **State:** already fixed. TASK-360 (7820797b): ExecuteProjectAsync now resolves the value with CallerProjects.Find, which matches the id, name or folder name, and asks for usage by the project's id.

The schema (line 43) describes the parameter as "Project ID or name", but the value goes unresolved to GetProjectUsageAsync, which filters on ProjectId. Asking for the project named "shop", which has usage, answers "No usage recorded for project 'shop'."

### SH-164: view_cost_report shows every owner's usage to any Dragon user, while the REST cost report is owner-scoped

- **Where:** `DraCode.KoboldLair/Agents/Tools/ViewCostReportTool.cs:67`
- **State:** confirmed, TASK-360

DragonService.cs:790 builds the tool with no session or owner filter, unlike most Keeper tools, which list GetVisibleProjects(session). A non-admin's 'summary', 'daily' and 'budget' return server-wide spend, and 'project' returns any project's spend given its id. GET /api/v1/cost-report filters the same data to the caller's own projects.

### SH-165: The /wyvern commands get_metrics and get_comparison expose all owners' projects, costs and tasks to any signed-in user

- **Where:** `DraCode.KoboldLair.Server/Services/CommandHandlers/MetricsCommandHandler.cs:59`
- **State:** confirmed, TASK-344

The /wyvern endpoint only requires an authenticated caller. GetMetricsAsync reads GetAllProjects() and the server-wide budget status, and GetComparisonAsync (line 166) returns any project's tasks by id, with no owner or permission check. A plain 'user' role therefore gets data that REST refuses with 404 or 403.

### SH-166: The /wyvern commands get_projects, get_hierarchy and get_project_agents return every owner's projects

- **Where:** `DraCode.KoboldLair.Server/Services/CommandHandlers/StatsCommandHandler.cs:106`
- **State:** confirmed, TASK-344

GetProjectsAsync returns GetAllProjects() as full Project objects (paths, security settings, owner) to any signed-in caller. GetHierarchyAsync (line 30) and GetProjectAgentsAsync (line 115) are unscoped too, whereas the REST stats endpoints apply CanAccess / VisibleProjects.

### SH-167: get_comparison leaves out the tasks of areas without a live Drake once any other area of the project has one

- **Where:** `DraCode.KoboldLair.Server/Services/CommandHandlers/MetricsCommandHandler.cs:186`
- **State:** confirmed, TASK-410

The file fallback runs only when drakes.Count == 0. DrakeExecutionService removes a Drake when all its area's tasks are Done (line 484) or when it is idle and blocked (line 342). With area A finished and area B running, the reply holds only B's tasks and totalTasks is too low.

### SH-168: get_hierarchy reports a project as analyzed when its analysis failed

- **Where:** `DraCode.KoboldLair.Server/Services/CommandHandlers/StatsCommandHandler.cs:59`
- **State:** confirmed, TASK-410

analyzed = p.Status >= ProjectStatus.Analyzed, and Failed is the last enum member. When a first analysis throws, ProjectService.cs:791 sets Failed while WyvernId and the loaded Wyvern remain, so the node shows analyzed: true with totalTasks 0 and status "working".

### SH-169: view_cost_report 'rate_limits' never says rate limiting is off; it lists limits as if enforced

- **Where:** `DraCode.KoboldLair/Agents/Tools/ViewCostReportTool.cs:166`
- **State:** confirmed, TASK-399

"Rate limiting is not enabled." needs a null limiter, but Program.cs always registers a ProviderRateLimiter. With RateLimiting:Enabled=false and a configured limit of 60 requests a minute, GetAllStatuses still returns the entry and the tool always shows "RPM: 0/60", since nothing is counted or enforced.

### SH-170: The cost report can fail with an overflow when a period's tokens exceed 2,147,483,647

- **Where:** `DraCode.KoboldLair.Server/Api/AgentsAndCostEndpoints.cs:57`
- **State:** confirmed, TASK-399

TotalTokens is an int and Enumerable.Sum over int is checked. If a month's usage across providers and projects adds up to more than 2.147 billion tokens, usage.Sum(u => u.TotalTokens) throws OverflowException and GET /cost-report?period=monthly fails instead of answering. ProjectStatsService sums as long, so it is not affected.

## failure-recovery

### SH-171: The retry backoff schedule (1, 2, 5, 15, 30 minutes) never takes effect: the next retry time is cleared right after it is set.

- **Where:** `DraCode.KoboldLair.Server/Jobs/FailureRecoveryJob.cs:277`
- **State:** confirmed, TASK-352

RetryTaskAsync sets task.NextRetryAt, then line 280 calls drake.UpdateTask(task, Unassigned). For Unassigned, that calls TaskTracker.ClearError (Drake.cs:2465-2468), which sets NextRetryAt to null (TaskTracker.cs:223). On the next failure RetryCount > 0, so SetError (TaskTracker.cs:204-207) sets a time only when the provider sent Retry-After. A task failing repeatedly with a network error is therefore retried on every 5-minute cycle, and its 5 retries are used up in about 25 minutes of cycles. Even without the clear, the delay is counted from the retry's start, and the 30-minute step, set by the 5th retry, would never be waited.

### SH-172: An automatic retry loses the previous error: the message ends after "Previous error: ".

- **Where:** `DraCode.KoboldLair.Server/Jobs/FailureRecoveryJob.cs:283`
- **State:** confirmed, TASK-352

Line 280 (drake.UpdateTask to Unassigned) has already set task.ErrorMessage to null through ClearError. Line 283 then builds "Retry 1/5 - Previous error: {task.ErrorMessage}" from that null. The saved task, and view_task_details, show "Retry 1/5 - Previous error: " with nothing after it.

### SH-173: retry_failed_task list shows ids that its retry action does not accept.

- **Where:** `DraCode.KoboldLair/Agents/Tools/RetryFailedTaskTool.cs:170`
- **State:** confirmed, TASK-398

Task ids are full GUIDs (TaskRecord.cs:8). The list prints only the first 8 characters and tells the caller to retry with "<task-id>". RetryFailedTaskAsync compares the whole id (t.Id == taskId), so retry with the listed id answers "not found in any project".

### SH-174: retry_failed_task lists and retries tasks of every owner's projects, not only the caller's.

- **Where:** `DraCode.KoboldLair/Agents/Tools/RetryFailedTaskTool.cs:98`
- **State:** already fixed on main (checked 2026-12-24)

list and retry loop over ProjectService.GetAllProjects(), and retry_all takes any project id. DragonService.cs:691 builds the tool with no user or owner filter. A signed-in user without view_all can see another person's failed tasks, texts and errors in chat and reset them, while POST /api/v1/tasks/{id}/retry answers 404 for the same task.

### SH-175: retry_all with no live Drake does not update the task store, so the REST views still show the tasks as Failed.

- **Where:** `DraCode.KoboldLair/Agents/Tools/RetryFailedTaskTool.cs:273`
- **State:** confirmed, TASK-398

The file fallback uses a TaskTracker with no Repository attached and calls no ITaskRepository method. The single-task path (DrakeFactory.ResetFailedTaskAsync) attaches the repository and calls ClearErrorAsync and SetStatusAsync. For a paused project after a server restart, retry_all resets the task files, but the rows read by GET /api/v1/tasks/{id} stay Failed until a Drake next changes those tasks.

### SH-176: A task a person chose to fail for good at the automatic attempt limit comes back as a new decision card when an earlier fix task finishes.

- **Where:** `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:346`
- **State:** confirmed, TASK-393

State: the task has 8 automatic attempts and an unfinished fix task, for example a monitor-* one. The person answers its attempt card with "Handle it automatically", so FailAttemptsSpentAsync fails it. When that fix task later becomes Done, ReopenFixedTasks matches the Failed task by link and time without checking the attempts-spent error. AttemptsLeft is still false, so ReopenFixedTasksAsync calls GiveUpAttemptsAsync, which parks the task on a new card although the person had already stopped it.

### SH-177: The status-change reason published for a reopened task contains the code fragment "_drake." before "Acceptance check failed".

- **Where:** `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:243`
- **State:** confirmed, TASK-404

Any reopen by the acceptance check publishes a TaskStatusChangedEvent whose reason reads "_drake.Acceptance check failed (attempt 1): ...", which TaskStatusChangedHandler logs as the error. The log messages at lines 53 and 70 have the same leftover from a rename.

## project-verification

### SH-178: A graceful server stop during verification is recorded as a failed check and concluded: it files a bogus fix task, or completes the project

- **Where:** `DraCode.KoboldLair.Server/Services/VerificationCheckRunner.cs:47`
- **State:** confirmed, TASK-358

ProcessRunner throws OperationCanceledException when the stopping token is cancelled; the broad catch turns it into ExitCode -1 and Passed=false. The loop in WyvernVerificationService (line 112) then fails every later step the same way. With a Critical step, VerificationFixTasks.AddAsync (no token) files 'Fix build failure: ... Error: Error executing check: ...canceled' and the project goes to InProgress. With only High steps (e.g. pytest) the run counts as Passed and the project becomes Completed without being verified.

### SH-179: After verification gives up, retry_verification always refuses, although the report tells the person to retry the verification

- **Where:** `DraCode.KoboldLair.Server/Services/WyvernVerificationService.cs:302`
- **State:** confirmed, TASK-397

GiveUp sets project status Failed and the report says 'fix the cause, then retry the project's verification'. RetryVerification (DragonService.cs:2500) returns false unless the status is AwaitingVerification. The project is still listed by action 'list', and action 'status' also suggests action 'run'. The person cannot re-run just the verification; retry_analysis sends the whole project back to New.

### SH-180: An empty VerificationSteps list from Wyrm disables both the checks and auto-detection, and Wyrm's prompt shows an empty list

- **Where:** `DraCode.KoboldLair.Server/Services/WyvernVerificationService.cs:87`
- **State:** confirmed, TASK-397

wyrmRec?.VerificationSteps ?? AutoDetect... falls back only on null, but the property defaults to an empty list (WyrmRecommendation.cs:71) and the prompt's output format shows "VerificationSteps": [] with no rule on filling it (WyrmPreAnalysisAgent.cs:123). A normal project whose recommendation has an empty or missing list becomes Skipped and Completed with no build run; auto-detection runs only with no recommendation file or an explicit null.

### SH-181: A cancelled verification fix counts as open forever, so a check that fails again gets neither a fix nor a give-up and the project stays InProgress

- **Where:** `DraCode.KoboldLair/Services/VerificationFixTasks.cs:91`
- **State:** confirmed, TASK-397

Both tests use Status != Done (lines 63 and 91), so a Cancelled 'Fix build failure:' task counts as open: GiveUpReason returns null and nothing is added. The service then sets InProgress. DrakeExecutionService counts cancelled tasks as finished, so every area is complete, no Drake is created and the cycle returns before the completion check. The project is not verified again and nobody is told.

### SH-182: A timed-out check can pass under a contains: or not_contains: criterion

- **Where:** `DraCode.KoboldLair.Server/Services/VerificationCheckRunner.cs:45`
- **State:** confirmed, TASK-397

EvaluateSuccessCriteria gets only the criterion, exit code and output; TimedOut is not considered. A step with SuccessCriteria 'not_contains:error' that hangs and is killed at its limit has output without 'error', so Passed is true with exit code -1.

### SH-183: A step priority in another case silently becomes Medium, so a failing critical build no longer blocks completion

- **Where:** `DraCode.KoboldLair.Server/Services/VerificationCheckRunner.cs:23`
- **State:** confirmed, TASK-397

Enum.TryParse is called without ignoreCase. A model-written step with "Priority": "critical" is recorded as Medium; when it fails, criticalFailed is empty, the verification is Passed and the project Completed.

### SH-184: KoboldLair:Verification:Enabled and SkipForImportedProjects are shipped in appsettings.json but no code reads them

- **Where:** `DraCode.KoboldLair.Server/Services/WyvernVerificationService.cs:40`
- **State:** confirmed, TASK-397

The constructor reads only TimeoutSeconds, AutoCreateFixTasks, RequireAllChecksPassing and MaxFixRounds. With Enabled=false verification still runs, and with SkipForImportedProjects=true (the shipped value) an imported project is still verified.

### SH-185: An error in verification itself repeats every cycle without end and notifies nobody

- **Where:** `DraCode.KoboldLair.Server/Services/WyvernVerificationService.cs:171`
- **State:** confirmed, TASK-397

With a corrupt wyrm-recommendation.json or an unreadable verification-fixes JSON, the catch sets VerificationStatus Failed but leaves the project in AwaitingVerification, so about every 30 seconds it is tried again, re-running all builds when the fix file is the broken one. No counter, no notification.

### SH-186: Auto-detection matches stack keywords as substrings, so JavaScript is taken for Java and MongoDB or Django for Go

- **Where:** `DraCode.KoboldLair.Server/Services/WyvernVerificationService.cs:266`
- **State:** confirmed, TASK-397

t.Contains(kw, OrdinalIgnoreCase): a TechnicalStack entry 'JavaScript' contains 'Java' and adds a Critical 'mvn compile -q', which exits 127 and makes the project give up. Reached only when the recommendation file exists with VerificationSteps null.

### SH-187: skip_verification tells the person the project is now 'Verified', but it becomes Completed

- **Where:** `DraCode.KoboldLair/Agents/Tools/SkipVerificationTool.cs:62`
- **State:** confirmed, TASK-397

The reply says "Project status has been updated to 'Verified'"; the callback (DragonService.cs:2562) sets ProjectStatus.Completed. No code sets the Verified status.

### SH-188: Warden's verification tools are not limited to the caller's own projects

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:2552`
- **State:** confirmed, TASK-360

The list, run, status, report and skip callbacks look the project up in ProjectService.GetAllProjects(), which returns every project, with no owner check. With sign-in on, one user's Dragon can read another owner's report or skip its verification by name. Outside this area's listed files; I did not check for a guard elsewhere in the session.

## lifecycle-layer

### SH-189: A merged feature is written above the "## [Unreleased]" heading when the changelog has no "## " heading, and recorded twice on the next merge

- **Where:** `DraCode.KoboldLair/Services/ProjectChangelog.cs:37`
- **State:** confirmed, TASK-405

CHANGELOG.md holding just "# Changelog" (a repository's own file with no sections). start = 1 and ["", Unreleased, ""] is inserted there, then lines[0] is non-empty, so a second blank is inserted and start becomes 2, a blank line; Unreleased is at 3. FindIndex(start+1, "## ") then finds Unreleased itself, so end = 3 and "### Added" plus the entry go in before the heading. The next merge searches only below the heading, does not find the entry, and adds it again.

### SH-190: The lifecycle and changelog commits also take whatever else was already staged, not exactly the files written

- **Where:** `DraCode.KoboldLair/Services/ProjectGit.cs:97`
- **State:** confirmed, TASK-405

CommitFilesAsync stages the listed files, then CommitChangesAsync runs Birko's CommitAsync, which is a plain `git commit -m` with no path list. In an imported repository with commits_on where the person has staged their own changes, a layer refresh commits those too under "docs: the lifecycle layer, by KoboldLair". The doc comments on RefreshLifecycleLayerAsync and CommitFilesAsync say exactly the written files are committed.

### SH-191: An unreadable features sidecar deletes every rendered feature folder

- **Where:** `DraCode.KoboldLair/Services/ProjectLayer.cs:115`
- **State:** confirmed, TASK-343

SpecificationService.LoadFeaturesAsync swallows every error (SpecificationService.cs:276) and leaves the feature list empty; the sidecar is written with a plain File.WriteAllTextAsync (line 225), so a refresh running during a save, or a file truncated by a kill, reads as no features. ProjectLayer.RenderFeaturesAsync then deletes all docs/features/FEATURE-* folders, writes "No features yet", and the deletion is committed when lifecycle commits are on. The folders return only at a later refresh that can read the sidecar.

### SH-192: An unreadable project-conventions.json is read as empty and then overwritten, losing all lasting records

- **Where:** `DraCode.KoboldLair/Services/ProjectConventions.cs:72`
- **State:** confirmed, TASK-343

LoadAsync returns an empty document on JsonException with no log. The next Wyrm run is told there are no records, merges into the empty document and saves over the file, so earlier records and retired reasons are gone and ids restart at 1. SaveAsync writes with File.WriteAllTextAsync rather than through a temp file, so a kill during a save can produce that file. The class comment says a record is never deleted.

### SH-193: A null humanTestPlan in analysis.json stops the whole plan rendering

- **Where:** `DraCode.KoboldLair/Services/ProjectPlanRenderer.cs:159`
- **State:** confirmed, TASK-409

`analysed?.HumanTestPlan.Where(...)` guards only analysed. A task whose analysis has "humanTestPlan": null deserializes to a null list (nothing normalises it), so RenderTask throws NullReferenceException, which AnalysedTasksAsync's catch does not cover. RenderAsync aborts before README.md and .plan-ids.json are written, and the layer refresh that follows a rendering is skipped, on every save; only a warning is logged. Traced in code; whether the configured models ever return null there was not checked.

### SH-194: Outside this area: resetting an imported project deletes tasks/, workspace/ and other files in the person's own repository

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1158`
- **State:** confirmed, TASK-342

ResetProjectAsync takes projectFolder from ResolveProjectFolder, which returns Metadata.SourcePath for an imported project whose folder exists. TryDelete then recursively deletes <SourcePath>/tasks, /workspace, /kobold-plans and /.worktrees, plus analysis.md, analysis.json and notifications.json there, while KoboldLair's own files in Paths.Output are left in place.

## notifications-and-previews

### SH-195: Feature-branch-ready notifications are filed under the project's id instead of its name, so the bell and Needs you never show them

- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs:1894`
- **State:** confirmed, TASK-351

UpdateFeatureStatus uses `var projectName = _projectId ?? "unknown"`. DrakeExecutionService creates Drakes with projectId: project.Id (a GUID), and Program.cs passes the value to NotifyFeatureBranchReady. The notification is stored at {ProjectsPath}/{guid}/notifications.json, while GET /notifications, GET /needs-you, the Git tab's merge and Dragon all look up by project.Name. The decision and escalation callbacks do resolve the name through the repository. The tests only call NotifyFeatureBranchReady with a name directly.

### SH-196: view_notifications is not owner-scoped: any user's chat lists, reads and dismisses other owners' notifications

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:716`
- **State:** already fixed on main (checked 2026-12-24)

The callbacks given to NotificationsTool use _projectService.GetAllProjects() and pass the named project straight to GetPendingNotifications and MarkAsRead. The decision gate and preview tools beside it use GetVisibleProjects(session). A non-admin's chat running action 'list' gets every project's name and unread count, and 'dismiss_all' with another person's project name marks theirs as read.

### SH-197: Project reset and deletion do not clear notifications held in memory; they come back, and a later project of the same name inherits them

- **Where:** `DraCode.KoboldLair.Server/Services/ProjectNotificationService.cs:155`
- **State:** confirmed, TASK-368

ResetProjectAsync only deletes notifications.json (ProjectService.cs:1161) and DeleteProjectAsync only deletes the folder. Nothing removes the entry in _pendingNotifications. The next Notify, or PersistAll at shutdown, writes the old list back, re-creating a deleted project's folder. A new project with the deleted one's name, possibly another person's, shows the old notifications.

### SH-198: Merging a feature through the chat leaves its merge_ready item unread in Needs you

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:673`
- **State:** confirmed, TASK-351

The REST merge marks the branch's feature_branch_ready notification as read (GitEndpoints.cs:79-84). Sentinel's onMerged hook only calls RecordMergeInChangelogAsync. After git_merge from the chat, an unread feature_branch_ready for that branch still reads as ready to merge.

### SH-199: A preview can publish files outside the workspace through a link in the middle of the folder path

- **Where:** `DraCode.KoboldLair/Services/PreviewService.cs:102`
- **State:** confirmed, TASK-349

IsInside compares paths as text, and IsLink checks only the last folder. If the workspace holds a link `out` pointing outside it, publishing `out/site` passes both checks when the target has site/index.html, and Collect copies those outside files to the public preview. Only a link as the last folder or below it is refused or skipped.

### SH-200: A folder whose index.html is a symlink is published without an index.html

- **Where:** `DraCode.KoboldLair/Services/PreviewService.cs:104`
- **State:** confirmed, TASK-409

File.Exists follows the link, so the 'holds no index.html' check passes. Collect then skips the linked index.html, and the publish succeeds with nothing to open at its address.

### SH-201: The notifications folder is derived differently from the project folder for names with invalid file name characters

- **Where:** `DraCode.KoboldLair.Server/Services/ProjectNotificationService.cs:168`
- **State:** confirmed, TASK-409

GetNotificationsPath replaces only space, / and \ with '-'. SpecificationService and ProjectService.SanitizeProjectName split on Path.GetInvalidFileNameChars and join with '_'. A project 'a/b' lives in a_b but its notifications go to a separate a-b folder, which reset and delete never touch. On Windows a name with '?' makes the save fail with only a warning, so its notifications are lost on restart.

### SH-202: view_notifications uses the project name as typed, so a different letter case works on a separate copy of the list

- **Where:** `DraCode.KoboldLair.Server/Services/ProjectNotificationService.cs:127`
- **State:** already fixed. At 5e2e449 the typed name went straight to the service. TASK-360 (7820797b) made the tool's callbacks resolve the project with projects.Find and pass project.Name to GetPendingNotifications and MarkAsRead. The other callers already use the stored name.

_pendingNotifications is a case-sensitive dictionary keyed by the given name, while the file path is lower-cased. With project 'My Shop' already loaded, dismiss_all for 'my shop' loads a second list from the same file and marks and saves that one. The bell still shows the notifications unread, and the next save of 'My Shop' overwrites the dismissal. Nothing resolves the name first, unlike the preview tool's FindProjectByName.

### SH-203: Reminder and keep texts always say 30 days, whatever Previews:ReminderDays is

- **Where:** `DraCode.KoboldLair.Server/Jobs/PreviewReminderJob.cs:22`
- **State:** confirmed, TASK-409

With KoboldLair:Previews:ReminderDays = 7 the notification raised after 7 days says the preview 'has been public for 30 days'. PreviewTool.cs:90 likewise answers 'the next reminder comes in 30 days' after setting it 7 days ahead. After a Keep the text is also wrong, as it counts from the Keep, not the publish.

## local-daemon

### SH-204: A stale state file whose pid was reused by a protected or system process crashes --daemon, --stop, --status and client discovery instead of reading as stale

- **Where:** `DraCode.KoboldLair.Discovery/DaemonState.cs:110`
- **State:** confirmed, TASK-408

Windows: the daemon is killed (or the machine rebooted), daemon.json stays, and its pid is now a protected process. process.HasExited and process.StartTime then throw Win32Exception "Access is denied" (checked with csrss on this machine). IsAlive catches only ArgumentException and InvalidOperationException, and no caller of Inspect catches it, so every verb and TryFindLocalDaemonAsync fail with an unhandled exception and the stale file is never cleared.

### SH-205: SpawnLocalDaemonAsync leaks other exceptions where DaemonUnavailableException is documented ("Thrown when no local daemon could be found or started")

- **Where:** `DraCode.KoboldLair.Discovery/LocalDaemon.cs:106`
- **State:** confirmed, TASK-408

If the --daemon starter has not exited within options.Wait (default 90 s, the same as the starter's own 90 s readiness wait), WaitForExitAsync throws a cancellation exception although the caller cancelled nothing. A missing server executable makes Process.Start (line 100) throw Win32Exception. A client catching DaemonUnavailableException misses both, and gets no log path.

### SH-206: A daemon that fails before its log is set up is reported as "see daemon.log", but nothing is written there

- **Where:** `DraCode.KoboldLair.Server/Daemon/DaemonCli.cs:78`
- **State:** confirmed, TASK-408

With malformed appsettings.json (WebApplication.CreateBuilder throws) or KoboldLair:Daemon:LogMaxBytes = 0 (the log options' validation throws in DaemonHost.Configure), the detached process dies with an unhandled exception before the file logger works. On Unix its stderr is /dev/null and on Windows it has no console, so the cause is lost and daemon.log is missing or holds only older lines.

### SH-207: On Windows --stop cannot signal the daemon when KOBOLDLAIR_HOME differs only by a trailing separator

- **Where:** `DraCode.KoboldLair.Discovery/DaemonPaths.cs:41`
- **State:** confirmed, TASK-408

Daemon started with KOBOLDLAIR_HOME=C:\kl, --stop run with KOBOLDLAIR_HOME=C:\kl\. Path.GetFullPath keeps the trailing separator, so both find the same daemon.json, but StopEventName hashes different strings. TryOpenExisting fails, --stop prints "Could not signal" and exits 1. Traced in code, not run.

## command-line-agent

### SH-208: The agent's ask_user never reaches the person in interactive mode: the message type is printed as unescaped Spectre markup and throws

- **Where:** `DraCode/Program.cs:110`
- **State:** confirmed, TASK-400

Birko's AskUserTool sends a message of type "prompt" before calling PromptCallback. RenderMessage has no "prompt" case, so its default branch builds "[dim][prompt] ...[/]". I ran that string through Spectre.Console 0.54.0: InvalidOperationException "Could not find color or style 'prompt'". AskUserTool catches it and returns "Error: getting user input failed: ...", so the callback at lines 514-550 never runs.

### SH-209: A failed task is reported as "completed successfully"

- **Where:** `DraCode/Program.cs:556`
- **State:** confirmed, TASK-400

Agent.RunAsync does not throw when the model call fails, the provider is not configured, the reply is cut or the iterations run out; it returns the conversation, and only RunWithOutcomeAsync says how the run ended. With no API key the output is "Provider 'OpenAI' is not properly configured." followed by "Task 1 completed successfully".

### SH-210: The closing line always reads N/N and the exit code is 0, even when tasks failed

- **Where:** `DraCode/Program.cs:566`
- **State:** confirmed, TASK-400

Both numbers are resolvedTasks.Count and no failure is counted. With 1 of 2 tasks caught as failed at line 561, it prints "All Tasks Complete (2/2)" and the process exits 0, so a script cannot detect the failure.

### SH-211: The shipped ${OPENAI_API_KEY}-style placeholders are never expanded, so setting the documented variable has no effect

- **Where:** `DraCode/Program.cs:368`
- **State:** confirmed, TASK-400

The override looks up an environment variable named after the setting key (apiKey / APIKEY), not the one named in the value, although the comment at line 365 gives OPENAI_API_KEY as the example. No code in the CLI or in Birko.AI expands "${...}". With the shipped appsettings.json and OPENAI_API_KEY set, the literal text "${OPENAI_API_KEY}" is used as the bearer key. The same lookup lets an unrelated variable named TYPE or MODEL override the provider's type or model.

### SH-212: A provider name with no exact match in the settings silently runs on the OpenAI client

- **Where:** `DraCode/Program.cs:371`
- **State:** confirmed, TASK-400

TryGetProperty at line 355 is case-sensitive, and a missing entry or missing type falls back to "openai". With --provider=Claude or --provider=zai and the shipped settings, providerConfig is empty, type becomes openai, and the run goes to the unconfigured OpenAI client with no warning beyond the Type row of the table.

### SH-213: The configured default provider is neither marked nor preselected in the provider list

- **Where:** `DraCode/Program.cs:299`
- **State:** confirmed, TASK-400

displayName (icon plus "(default)") and defaultProviderIndex are computed but never used; AddChoice gets the bare name in file order. With "Provider": "claude" and the shipped six providers, the list opens on openai, so pressing Enter picks openai and the configured provider has no effect.

### SH-214: The Verbose and Interactive settings are read but always overwritten by a prompt

- **Where:** `DraCode/Program.cs:313`
- **State:** confirmed, TASK-400

The prompts at lines 313 and 326 depend only on whether the argument was given. With "Interactive": false in the settings and no argument, the question is still asked and its answer replaces the setting. In a non-interactive terminal this throws NotSupportedException, so --provider and --task alone cannot run unattended.

### SH-215: PromptTimeout cannot take effect for a console prompt

- **Where:** `DraCode/Program.cs:538`
- **State:** confirmed, TASK-400

The callback calls the blocking AnsiConsole.Ask before any await, so AskUserTool gets the task back only after the person has answered, and only then starts its timeout timer. With --prompt-timeout=5 and no answer it would wait forever. Hidden at present by the ask_user failure at line 110.

### SH-216: A task that is a single quote character crashes the program

- **Where:** `DraCode/Program.cs:427`
- **State:** confirmed, TASK-400

For a task of just " or ', StartsWith and EndsWith are both true, and candidate[1..^1] on a one-character string throws ArgumentOutOfRangeException outside any try, so no task runs.

### SH-217: Untitled multi-line text from display_text has its first line shown as a title

- **Where:** `DraCode/Program.cs:81`
- **State:** confirmed, TASK-400

DisplayTextTool sends the text alone when there is no title. RenderMessage splits at the first newline and uses the first line as the panel heading, so an untitled "a\nb" shows as heading "a" with body "b".

## git-workflow

### SH-218: feature_branch_ready notifications are stored under the project id, but every reader looks under the project name

- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs:1894`
- **State:** confirmed, TASK-351

UpdateFeatureStatus passes `_projectId ?? "unknown"` as projectName; Program.cs:542 hands it unchanged to NotifyFeatureBranchReady, which saves to {ProjectsPath}/{project id}/notifications.json. DrakeExecutionService creates Drakes with projectId: project.Id. GitEndpoints.cs:79, NeedsYouEndpoints.cs:74 and the bell read by project.Name. So a completed feature never shows as ready to merge, the merge has nothing to retire, and a stray folder named by the id appears. DecisionParking.RaiseDecisionCallback resolves the name correctly.

### SH-219: The worktree use count is per Drake (per area), so one area's finished run can force-remove a worktree another area's Kobold is using

- **Where:** `DraCode.KoboldLair/Orchestrators/WorktreeManager.cs:121`
- **State:** confirmed, TASK-395

Feature F has tasks in areas backend and frontend, each with its own Drake and its own _worktreeUsers, sharing .worktrees/feature-F. The backend run commits and ends while the frontend run is still planning or has written nothing: others == 0 and git status is clean, so the worktree is removed with --force under the running Kobold. If the folder is then recreated by writes, `git rev-parse --git-dir` in it finds the parent repository, so later work is committed to the main checkout's branch.

### SH-220: A worktree is not counted as used between being prepared and AcquireWorktree, so a run ending in that gap can remove it

- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs:1412`
- **State:** confirmed, TASK-395

ExecuteTaskAsync gets the existing worktree at 1412, awaits SummonKoboldAsync, and only calls AcquireWorktree at 1451. If another run of the same feature in the same Drake ends clean in between, ReleaseWorktreeAsync sees others == 0 and removes it. Lines 1433-1437 then recreate only a plain `workspace` folder (Directory.CreateDirectory), which git treats as part of the main repository. Traced by reading, not reproduced.

### SH-221: Feature branches of an imported project are created in the KoboldLair folder's repository, while worktrees, the Git tab and merges use the source repository

- **Where:** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:306`
- **State:** confirmed, TASK-355

ProjectService.CreateWyvernFor passes project.Paths.Output as Wyvern's _outputPath, and CreateFeatureBranchAsync creates the branch there. For IsExistingProject, WorktreeManager.GetProjectFolder returns SourcePath, so `git worktree add` at WorktreeManager.cs:101 names a branch that repository lacks and returns null. The task then runs in, and commits to, whatever branch the imported source has checked out, and the Git tab lists no feature branch.

### SH-222: The branch list and diff answer 500 for a repository that has no branch called main

- **Where:** `DraCode.KoboldLair.Server/Api/GitEndpoints.cs:31`
- **State:** already fixed. Fixed by TASK-372 (251b17f9): the endpoints ask GetBaseBranchAsync (the remote's default, main, master, develop, trunk, else the checked-out branch), and ListBranchReviewsAsync answers empty when the base does not exist.

An imported repository on `master`: GitService.ListBranchesAsync runs `git rev-list --left-right --count main...master`, which fails and throws GitCommandException. Neither ListBranchReviewsAsync nor the endpoint catches it. GetBranchReviewAsync catches only ArgumentException, so the diff route fails the same way.

### SH-223: Git routes answer 500 when git is not installed

- **Where:** `DraCode.KoboldLair.Server/Api/GitEndpoints.cs:30`
- **State:** confirmed, TASK-405

GitService.IsRepositoryAsync runs git through ProcessRunner, which throws Win32Exception when the program cannot start. Only GetVersionAsync catches that, and the endpoint calls IsRepositoryAsync without checking IsGitInstalledAsync, so the list throws instead of returning repository: false.

### SH-224: Committing a list of files also commits anything already staged, though its comment says exactly those files

- **Where:** `DraCode.KoboldLair/Services/ProjectGit.cs:108`
- **State:** confirmed, TASK-405

CommitFilesAsync stages the files, then runs a plain `git commit` of the whole index. After a failed task commit in the project folder (StageAllAsync ran, the commit did not), the next changelog or lifecycle-layer commit takes the task's staged code with it under a 'docs:' message.

### SH-225: A merged branch is not deleted when the repository is on a branch other than main

- **Where:** `DraCode.KoboldLair.Server/Api/GitEndpoints.cs:77`
- **State:** confirmed, TASK-405

MergeAsync checks out the original branch again after merging into main. `git branch -d` checks that the branch is merged into HEAD (or its upstream), not into main, so with e.g. `develop` checked out the fully merged branch is refused and the answer has deleted: false. The changelog entry is skipped in the same state.

### SH-226: A task with no feature worktree may commit .worktrees/ entries into the project's repository

- **Where:** `DraCode.KoboldLair/Orchestrators/TaskCompletionPipeline.cs:303`
- **State:** confirmed, TASK-355

CommitTaskCompletionAsync runs `git add -A` in the project folder when there is no worktree. Worktrees live in <repo>/.worktrees and no code writes an ignore rule for that folder in project repositories (only the ad-hoc /kobold mode does, for .koboldlair). While any feature worktree exists, git adds it as an embedded repository (gitlink), which also makes a run that changed nothing look like it had something to commit. Based on git's documented behaviour, not reproduced.

### SH-227: Project folders inside another git checkout get no repository of their own

- **Where:** `DraCode.KoboldLair/Services/ProjectGit.cs:33`
- **State:** confirmed, TASK-376

InitRepositoryAsync calls GitService.InitAsync, which returns early when `git rev-parse --git-dir` succeeds, and that also succeeds in a subfolder of an outer repository. With ProjectsPath (default ./projects) under a source checkout, no repository is created, and branches, `git add -A` commits and worktrees act on the outer repository.

### SH-228: Sentinel's git tools use the KoboldLair folder for imported projects, and create a folder for an unknown name

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:668`
- **State:** confirmed, TASK-360

getProjectFolder calls ProjectService.CreateProjectFolder(name), which returns {ProjectsPath}/{sanitized name} and never SourcePath, so git_diff and git_merge on an imported project look in the wrong repository. A mistyped project name creates a folder and initialises a repository instead of answering that there is no such project.

## workspace-security

### SH-229: manage_external_paths can list, grant and revoke paths on another owner's project when given its id

- **Where:** `DraCode.KoboldLair/Agents/Tools/ExternalPathTool.cs:229`
- **State:** already fixed on main (checked 2026-12-24)

ResolveProjectId matches only the session's visible projects but returns an unmatched value as given; the callbacks (DragonService.cs:759-778) pass it to IProjectRepository, whose GetById has no owner check. A non-admin who gives another owner's exact project id reads or changes that project's allowed paths. It also makes the tool's own 'Project not found' branches unreachable: 'list' for an unknown project answers 'No external paths are allowed'.

### SH-230: Ad-hoc /kobold runs start commands with the server's whole environment, secrets included, and ignore RequireCommandSandbox

- **Where:** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:144`
- **State:** confirmed, TASK-350

CommandSandbox is set only in Drake.SummonKoboldAsync (Drake.cs:470). RunAdhocAsync creates its Kobold through KoboldFactory.CreateKobold and never sets it, so RunCommandTool.Sandbox is null and the request runs as built, inheriting the process environment (JWT secret, master key, provider keys).

### SH-231: A path given with a trailing separator cannot be revoked

- **Where:** `DraCode.KoboldLair/Data/Repositories/Sql/SqlProjectRepository.cs:377`
- **State:** confirmed, TASK-364

Adding stores Path.TrimEndingDirectorySeparator(GetFullPath(path)); removing compares plain GetFullPath(path), which keeps the separator. Add 'C:\\b\\' stores 'C:\\b'; remove 'C:\\b\\' answers that the path was not in the allowed list, and access stays.

### SH-232: A grant to a strict project is reported as giving Kobolds access, which it does not

- **Where:** `DraCode.KoboldLair/Agents/Tools/ExternalPathTool.cs:168`
- **State:** confirmed, TASK-396

In strict mode RelaxForGrantedPaths changes nothing and Drake.GrantedPathsFor returns none, yet the reply says 'Agents (Kobolds) working on this project can now read/write files in this location', with no mode note.

### SH-233: An imported project's discovered reference folders stay closed until the server restarts

- **Where:** `DraCode.KoboldLair/Services/ProjectService.cs:1549`
- **State:** already fixed. Fixed by TASK-364 (d2d3356b): the import calls SandboxModes.RelaxForGrantedPaths right after AutoConfigureExternalPaths and saves the project.

AutoConfigureExternalPaths adds the source and referenced folders to AllowedExternalPaths without SandboxModes.RelaxForGrantedPaths, so the project stays in 'workspace' mode and Kobolds and bubblewrapped commands get none of the reference folders. The next startup (RelaxProjectsWithGrantedPathsAsync) moves it to 'relaxed', so its reach changes on a restart.

### SH-234: Dragon keeps external paths after the last one is revoked, or after switching to a project with none

- **Where:** `DraCode.KoboldLair/Agents/DragonAgent.cs:256`
- **State:** confirmed, TASK-364

UpdateProjectContext replaces Options.AllowedExternalPaths only when the new list has entries. After the only path is revoked (RefreshDragonContextForProject passes an empty list), or select_project moves from a project with grants to one without, Dragon's read_file and list_files still accept the old paths until select_home.

### SH-235: Dragon reads granted external paths whatever the project's sandbox mode

- **Where:** `DraCode.KoboldLair.Server/Services/DragonService.cs:1184`
- **State:** confirmed, TASK-364

DragonService passes project.Security.AllowedExternalPaths unfiltered to UpdateProjectContext (also lines 946 and 1366), with no SandboxModes.GrantsExternalPaths check. For a strict project with a stored path, Dragon's file tools can read it, while SandboxModes describes the mode as applying to the file tools.

### SH-236: The .sandbox folder (home, NuGet, npm and pip caches) can be committed to a new project's repository

- **Where:** `DraCode.KoboldLair/Services/ProjectCommandSandbox.cs:65`
- **State:** confirmed, TASK-396

For a non-imported project the git repository is the project folder itself, where .sandbox is created. A task with no feature worktree commits in that folder with 'git add -A' (TaskCompletionPipeline.CommitTaskCompletionAsync, GitService.cs:155), and I found no code writing a .gitignore or exclude for it. After a Kobold ran 'dotnet restore', the package cache goes into the task's commit.

### SH-237: A granted folder that is later deleted would stop every command of a relaxed project under bubblewrap

- **Where:** `DraCode.KoboldLair/Services/ProjectCommandSandbox.cs:52`
- **State:** confirmed, TASK-396

Allowed paths go to BubblewrapOptions.WritablePaths unchecked, and BubblewrapSandbox.WrapperArguments emits '--bind path path' for each without an existence check (it checks only system paths). bwrap exits with an error when a bind source is missing, so every run_command and verification step fails. Traced in code, not run.

### SH-238: Adding a path that does not exist says it 'will be allowed' but never stores it

- **Where:** `DraCode.KoboldLair/Agents/Tools/ExternalPathTool.cs:156`
- **State:** confirmed, TASK-396

The branch returns the warning 'Are you sure you want to add it? The path will be allowed but agents won't be able to access it until it's created' without calling _addExternalPath, and the tool has no confirm argument, so repeating the call gives the same warning and the path can never be added before it exists.
