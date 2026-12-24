---
area: kobold-runs
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Api/RunsEndpoints.cs
  - DraCode.KoboldLair.Server/Models/WebSocket/KoboldRunRequest.cs
  - DraCode.KoboldLair.Server/Models/WebSocket/KoboldWireMessage.cs
  - DraCode.KoboldLair.Server/Services/IKoboldRunModeHandler.cs
  - DraCode.KoboldLair.Server/Services/KoboldEndpointService.cs
  - DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs
  - DraCode.KoboldLair/Data/Entities/RunEntity.cs
  - DraCode.KoboldLair/Data/Repositories/Sql/SqlRunRepository.cs
  - DraCode.KoboldLair/Events/Run/KoboldRunEvent.cs
  - DraCode.KoboldLair/Services/IRunStore.cs
  - DraCode.KoboldLair/Services/RunEvents.cs
  - DraCode.KoboldLair/Services/RunRegistry.cs
shaped-by: [FEATURE-017, FEATURE-018, FEATURE-026]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Kobold runs

## Purpose

A run is one execution of a Kobold, known by its run id. This capability lets a client start a run directly, either in a folder of its own choice (ad-hoc) or for one task of a project, over REST or the `/kobold` WebSocket. It streams what the Kobold does while it works and keeps a record of every run, the pipeline's own included, that can be read after the run ends and after a server restart. The web client's run screens, API clients and the command line depend on it.

## Requirements

### Requirement: Start a run over REST

The system SHALL accept `POST /api/v1/runs` with a JSON body naming a `mode`, start the run in the background, and answer 202 with `runId`, `mode` and `worktree` and a `Location` of `/api/v1/runs/{runId}` without waiting for the run.

#### Scenario: Ad-hoc run accepted

- **Given** an existing folder on the server and git installed
- **When** a caller posts `{ "mode": "adhoc", "cwd": "<folder>", "prompt": "Add a readme" }`
- **Then** the answer is 202 with a new `runId`, `mode` `adhoc` and the worktree path the run will use

#### Scenario: Project run accepted

- **Given** a running project with a ready task
- **When** a caller posts `{ "mode": "project", "projectId": "...", "taskId": "..." }`
- **Then** the answer is 202 with `mode` `project` and `worktree` null

### Requirement: The mode must be known

The system SHALL accept only the modes `adhoc` and `project`, compared without regard to case, and refuse any other or missing mode before a run is recorded.

#### Scenario: Unknown mode over REST

- **Given** a signed-in caller
- **When** it posts `{ "mode": "batch" }`
- **Then** the answer is 400 with `unknown mode 'batch'`

#### Scenario: Missing mode over REST

- **Given** a signed-in caller
- **When** it posts a body without `mode`
- **Then** the answer is 400 with `missing 'mode' in request body`

### Requirement: A refused start is recorded as failed

The system SHALL record a run that fails its start checks as `failed` with the reason as its summary, and answer a REST start with 400 and the reason for a caller's mistake or 500 with `failed to start run` for anything else.

#### Scenario: Project does not exist

- **Given** no project with the given id
- **When** a caller posts a `project` run for it
- **Then** the answer is 400 with `project '<id>' not found`
- **And** the run is listed as `failed` with that text as its summary

### Requirement: REST run routes need sign-in

The system SHALL offer the `/api/v1/runs` routes only when JWT sign-in is enabled, and require the `view_own` permission on each of them, starting a run included.

#### Scenario: Sign-in switched off

- **Given** a server with JWT sign-in off
- **When** a client calls `GET /api/v1/runs`
- **Then** the route does not exist, while the `/kobold` WebSocket still accepts connections

### Requirement: Run over a WebSocket

The system SHALL start one run per `/kobold` connection from the first message, which carries the same fields as the REST body, and send that run's frames on the same connection.

#### Scenario: First message starts the run

- **Given** an open `/kobold` connection
- **When** the client sends a valid `adhoc` payload
- **Then** the first frame back is `kobold_run_started` with `runId`, `seq` 0, `mode` and `worktree`
- **And** the run's events follow

#### Scenario: Later messages are ignored

- **Given** a connection whose run is in progress
- **When** the client sends another payload
- **Then** no second run is started

### Requirement: WebSocket start errors

The system SHALL answer an unusable first message or a refused start on `/kobold` with a single `error` frame carrying the reason, and relay nothing more on that connection.

#### Scenario: Payload is not JSON

- **Given** an open `/kobold` connection
- **When** the first message is not valid JSON
- **Then** an `error` frame arrives whose message starts with `invalid initial payload:` and whose run id is all zeros

#### Scenario: Start refused

- **Given** an open `/kobold` connection
- **When** the first message asks for an ad-hoc run without a prompt
- **Then** an `error` frame arrives with the run's id and `ad-hoc mode requires 'prompt' (the task to run)`

### Requirement: An oversized WebSocket message is refused

The system SHALL close a `/kobold` connection whose message is larger than `KoboldLair:WebSocket:MaxMessageBytes` (4 MiB by default) with the close status MessageTooBig, without parsing the message.

#### Scenario: First message too large

- **Given** the default limit
- **When** the client's first message is 5 MiB
- **Then** the socket is closed with MessageTooBig and no run is recorded

### Requirement: A disconnect does not stop the run

The system SHALL let a started run go on to its end when its client closes the WebSocket or stops reading, and only stop sending frames.

#### Scenario: Client leaves early

- **Given** a run started over `/kobold`
- **When** the client closes the connection before the run ends
- **Then** the Kobold keeps working and the run's record still reaches its final status

### Requirement: Frames report the run's events

The system SHALL send each run event as a JSON frame with `type`, `runId` and `seq`, camelCase and without null fields: `kobold_tool_call` for a tool call's start and result, `kobold_reflect` for a self-assessment, `kobold_stream` for a plan step change, and `kobold_complete` or `error` at the end.

#### Scenario: Tool call

- **Given** a watched run
- **When** the Kobold calls a tool
- **Then** one `kobold_tool_call` frame with `phase` `started`, the tool's name and its input arrives, and another with `phase` `result` and a preview of the result, cut to 500 characters plus `...`

#### Scenario: Plan step finished

- **Given** a watched run that works a plan
- **When** a step changes status
- **Then** a `kobold_stream` frame carries `stepIndex`, `stepStatus`, `completedSteps` and `totalSteps`

### Requirement: Only a finished Kobold completes a run

The system SHALL end a run's stream with `kobold_complete`, `finalStatus` `Done`, only when the Kobold's status is Done, and with an `error` frame otherwise.

#### Scenario: Kobold fails

- **Given** a watched run
- **When** the Kobold ends as failed with an error message
- **Then** the last frame is `error` with that message

#### Scenario: Run stops with work left

- **Given** a watched run whose Kobold stops because its task waits on a person's answer
- **When** the run ends with no error recorded
- **Then** the last frame is `error` with `Run ended with status Working`

### Requirement: Live events are not replayed

The system SHALL deliver to a watcher only the events published after it attached, numbered in order per run, so a watcher that joins late does not receive the earlier ones.

#### Scenario: Late watcher

- **Given** a run that has already made several tool calls
- **When** a client opens its event stream
- **Then** the first event it gets is the next one published, with its higher sequence number

### Requirement: A slow watcher loses its oldest events

The system SHALL hold at most 256 undelivered events for each watcher of a run and drop that watcher's oldest ones beyond that, without slowing the run or its other watchers.

#### Scenario: Watcher falls behind

- **Given** a watcher that has not read 256 waiting events
- **When** another event is published
- **Then** its oldest waiting event is dropped, which it sees as a gap in `seq`

### Requirement: Watch a run as server-sent events

The system SHALL stream a run's frames at `GET /api/v1/runs/{id}/events` as `text/event-stream`, with the frame's type as `event`, its JSON as `data` and its sequence as `id`, and end the stream after the `kobold_complete` or `error` frame.

#### Scenario: Watching to the end

- **Given** a run in progress owned by the caller
- **When** the caller opens the stream and the run completes
- **Then** the last event is `kobold_complete` and the response ends

### Requirement: The stream of an ended run closes at once

The system SHALL answer a stream opened on a run that has already ended with one closing frame built from its record: `kobold_complete` with its step counts for a completed run, or `error` with its summary for a failed one.

#### Scenario: Run already failed

- **Given** a run recorded as `failed` with the summary `server restarted`
- **When** its owner opens the event stream
- **Then** one `error` event with that message arrives and the stream ends

### Requirement: Idle streams are kept open

The system SHALL send a comment line on a run's event stream whenever nothing was sent for 15 seconds.

#### Scenario: Long model call

- **Given** an open event stream on a run in progress
- **When** 15 seconds pass without an event
- **Then** the client receives a `heartbeat` comment and the stream stays open

### Requirement: Read a run's status

The system SHALL return at `GET /api/v1/runs/{id}` the run's `mode`, `projectId`, `taskId`, `prompt`, `status` (`pending`, `running`, `completed` or `failed`), `startedAt`, `completedAt`, `completedSteps`, `totalSteps` and `summary`, during the run and after it ends.

#### Scenario: Completed run

- **Given** a run whose Kobold finished
- **When** its owner reads it
- **Then** `status` is `completed`, `summary` is `Done` and `completedAt` is set

#### Scenario: Run just registered

- **Given** a run whose Kobold has not reported anything yet
- **When** its owner reads it
- **Then** `status` is `pending`

### Requirement: Another caller's run is not found

The system SHALL answer 404 for the status and the event stream of a run that does not exist or belongs to someone else, unless the caller holds `view_all`. A run without an owner is found only with `view_all`.

#### Scenario: Someone else's run

- **Given** a run started by another user
- **When** a caller without `view_all` reads it or opens its event stream
- **Then** the answer is 404, the same as for an unknown id

### Requirement: A final status never changes

The system SHALL keep a run's status, summary and end time as they were when it first reached `completed` or `failed`, whatever events arrive later.

#### Scenario: Late event

- **Given** a run recorded as `failed`
- **When** another event of that run arrives
- **Then** it still reads `failed` with the first reason

### Requirement: List runs

The system SHALL return at `GET /api/v1/runs` the caller's own runs, newest first, and every run only for a caller with `view_all` who asks with `scope=all`.

#### Scenario: Scope ignored for ordinary users

- **Given** a caller without `view_all`
- **When** it lists runs with `scope=all`
- **Then** only its own runs are returned

### Requirement: List a project's runs

The system SHALL narrow the run list to one project with `projectId`, and with `adhoc=true` add the caller's own runs that belong to no project. The list stays limited to the caller's runs unless `scope=all` applies.

#### Scenario: Project with ad-hoc runs

- **Given** a caller with two runs in a project and one ad-hoc run
- **When** it lists runs with that `projectId` and `adhoc=true`
- **Then** all three runs are returned

#### Scenario: Project not visible

- **Given** a project the caller does not own
- **When** a caller without `view_all` lists runs with its id
- **Then** the answer is 404

### Requirement: Pipeline runs are recorded too

The system SHALL record each run the project pipeline starts by itself with the mode `pipeline`, its project and task, and the project's owner as its owner, so it can be listed, read and watched like any other run.

#### Scenario: Automatic task run

- **Given** a project owned by a user
- **When** the pipeline starts a Kobold on one of its tasks
- **Then** the user's run list shows a run with `mode` `pipeline`, that project and that task

### Requirement: Only the start of the request is kept

The system SHALL keep of a run's request text only its first non-empty line, cut to 200 characters followed by `…` when longer.

#### Scenario: Long prompt

- **Given** an ad-hoc prompt of several paragraphs with a first line of 300 characters
- **When** the run is listed
- **Then** `prompt` holds the first 200 characters and `…`

### Requirement: Run records survive a restart

The system SHALL store each run's record in the configured database (`runs`) whenever what it shows changes, write the pending ones when it stops, and load them at startup.

#### Scenario: Finished run after a restart

- **Given** a completed run
- **When** the server restarts
- **Then** the run is still listed with its status, step counts and summary

#### Scenario: Database write fails

- **Given** a database that refuses a write
- **When** a run's record changes
- **Then** a warning is logged and the run goes on with its record in memory

### Requirement: Runs cut by a restart read failed

The system SHALL mark every stored run still `pending` or `running` at startup as `failed` with the summary `server restarted`.

#### Scenario: Server killed during a run

- **Given** a run stored as `running` when the server was killed
- **When** the server starts again
- **Then** the run reads `failed`, `server restarted`, with an end time

### Requirement: At most 1,000 runs are kept

The system SHALL keep up to 1,000 run records and, when a new run goes over that, delete the ended runs that finished longest ago, never one still in progress. At startup it loads the newest 1,000 and deletes the rest.

#### Scenario: Limit reached

- **Given** 1,000 recorded runs, some of them ended
- **When** another run starts
- **Then** the ended run that finished first is deleted and answers 404 from then on

### Requirement: Ad-hoc start checks

The system SHALL refuse an ad-hoc run at its start when the folder (`cwd`, or `workingDirectory`) or the request (`prompt`, or `task`) is missing, when the folder does not exist, or when git is not installed.

#### Scenario: No folder given

- **Given** a request with a prompt only
- **When** it is posted in `adhoc` mode
- **Then** the answer is 400 with `ad-hoc mode requires 'cwd' (working directory)`

#### Scenario: Folder does not exist

- **Given** a `cwd` that is not on the server
- **When** the run is posted
- **Then** the answer is 400 with `cwd '<cwd>' does not exist`

### Requirement: Ad-hoc work is kept apart from the folder

The system SHALL do an ad-hoc run's work in its own git worktree at `<cwd>/.koboldlair/.worktrees/r-<runId>`, on a new branch `kobold/adhoc-<runId>` made from the commit the folder is on, so the caller's checked-out files are not edited.

#### Scenario: Run in a repository

- **Given** a folder that is a git repository on branch `dev`
- **When** an ad-hoc run starts there
- **Then** its branch starts at the commit `dev` points to and the Kobold works in the worktree

### Requirement: A folder without git is made a repository

The system SHALL turn an ad-hoc folder that is not in a git repository into one, add `.koboldlair/.gitignore` that ignores `.worktrees/`, and commit its existing files as `chore: koboldlair initial snapshot` before the run.

#### Scenario: Plain folder

- **Given** a folder with files and no git repository
- **When** an ad-hoc run starts there
- **Then** the folder becomes a repository holding one snapshot commit, and the run works from it

#### Scenario: Repository without commits

- **Given** a folder that is a git repository with no commits
- **When** an ad-hoc run is started there
- **Then** the start is accepted and the run then fails with a message asking for an initial commit

### Requirement: Ad-hoc agent type

The system SHALL use the `agentType` of an ad-hoc request, trimmed and in lower case, or else the type matching the most files in the folder by extension, or else `coding`. Files under `.git`, `.koboldlair`, `node_modules`, `bin`, `obj` and `dist` do not count.

#### Scenario: Detected from files

- **Given** a folder with ten `.py` files and two `.js` files
- **When** an ad-hoc run gives no agent type
- **Then** a `python` Kobold does the work

#### Scenario: Nothing to detect

- **Given** a folder with only `.txt` files
- **When** an ad-hoc run gives no agent type
- **Then** a `coding` Kobold does the work

### Requirement: Ad-hoc runs have no plan

The system SHALL run an ad-hoc request as a single Kobold without an implementation plan or a project, with an iteration budget of 30.

#### Scenario: Step counts stay zero

- **Given** an ad-hoc run that finished
- **When** its owner reads it
- **Then** `projectId` is null and `completedSteps` and `totalSteps` are 0

### Requirement: Ad-hoc results are committed to the run's branch

The system SHALL commit what the Kobold changed to the ad-hoc branch, authored by `Kobold-<agentType>`, with a message `feat:` plus the request's first line cut to 72 characters, and leave the branch and worktree for the caller to merge. This also applies when the Kobold ended as failed without an exception.

#### Scenario: Merge the result

- **Given** an ad-hoc run that completed and was committed
- **When** the caller merges `kobold/adhoc-<runId>` in the folder
- **Then** the Kobold's changes arrive in the caller's branch

### Requirement: A broken ad-hoc run is cleaned up

The system SHALL, when an ad-hoc run breaks with an exception during its setup or its work, remove its worktree, delete its branch, and end the run as `failed` with the error.

#### Scenario: Worktree cannot be created

- **Given** an accepted ad-hoc run
- **When** git refuses to create the worktree
- **Then** the branch made for it is deleted and the run reads `failed` with `failed to create worktree at '<path>'`

### Requirement: Old ad-hoc worktrees are removed

The system SHALL, at the start of each ad-hoc run, remove the folder's ad-hoc worktrees last modified more than 7 days ago, except those of runs still in progress. Their branches stay.

#### Scenario: Stale worktree

- **Given** a worktree of a run that finished ten days ago in the same folder
- **When** a new ad-hoc run starts there
- **Then** the old worktree is removed and its `kobold/adhoc-` branch is still there

### Requirement: Project run start checks

The system SHALL refuse a project run at its start unless it names a `projectId` and `taskId`, the project exists and its execution state is Running, and the task is in one of the project's task files.

#### Scenario: Paused project

- **Given** a paused project
- **When** a run of one of its tasks is posted
- **Then** the answer is 400 with `project '<name>' is Paused; resume it before running tasks`

#### Scenario: Unknown task

- **Given** a running project
- **When** a run is posted with a task id that is in none of its task files
- **Then** the answer is 400 with `task '<id>' not found in any task file of project '<name>'`

#### Scenario: Someone else's project

- **Given** a running project owned by another user
- **When** a caller with only `view_own` posts a run of one of its ready tasks
- **Then** the run starts, since the project's owner is not checked

### Requirement: Only a ready task can be run

The system SHALL refuse a project run whose task is not ready: already finished, waiting on a person, or waiting on dependencies that are not done.

#### Scenario: Dependency not done

- **Given** a task that depends on an unfinished task
- **When** a run of it is posted
- **Then** the answer is 400 saying the task is not an unassigned, ready task in the project

### Requirement: A project run follows the pipeline's task flow

The system SHALL execute a project run as the pipeline executes a task: in the worktree of the task's feature branch, with planning when it is enabled, and with the task's status and commit handled at its end.

#### Scenario: Task finished by a direct run

- **Given** a ready task of a feature
- **When** a project run of it succeeds
- **Then** the work is taken through the task's completion as for an automatic run, and the run's events carry the run id given to the caller

#### Scenario: Planning fails

- **Given** planning is enabled and the planner gives no plan
- **When** a project run is started
- **Then** the task fails, but the run sends no closing frame and stays `pending` until the server restarts

### Requirement: The project's Kobold limit holds

The system SHALL not start a Kobold for a project run when the project's limit of parallel Kobolds is reached; the start is accepted, and the run then ends as `failed`.

#### Scenario: Limit reached

- **Given** a project whose allowed Kobolds are all working
- **When** a run of a ready task is posted
- **Then** the answer is 202 and the run ends with `kobold parallel limit reached for this project; try again shortly`
