---
area: server-hosting
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.AppHost/AppHost.cs
  - DraCode.KoboldLair.Server/Api/ApiV1Endpoints.cs
  - DraCode.KoboldLair.Server/Api/LayoutEndpoints.cs
  - DraCode.KoboldLair.Server/Api/ResourceEndpoints.cs
  - DraCode.KoboldLair.Server/Helpers/LogFormatHelper.cs
  - DraCode.KoboldLair.Server/Models/WebSocket/WebSocketRequest.cs
  - DraCode.KoboldLair.Server/Program.cs
  - DraCode.KoboldLair.Server/Services/ShutdownFlushService.cs
  - DraCode.KoboldLair.Server/Services/WebSocketCommandHandler.cs
  - DraCode.KoboldLair.Server/Services/WebSocketLimits.cs
  - DraCode.KoboldLair.Server/Services/WebSocketSend.cs
  - DraCode.KoboldLair.Server/appsettings.Production.json
  - DraCode.KoboldLair.Server/appsettings.Testing.json
  - DraCode.KoboldLair.Server/appsettings.json
  - DraCode.KoboldLair.Server/appsettings.local.example.json
  - DraCode.KoboldLair/Data/Entities/UserLayoutEntity.cs
  - DraCode.KoboldLair/Data/Repositories/Sql/SqlLayoutRepository.cs
  - DraCode.KoboldLair/Models/Configuration/KoboldLairConfiguration.cs
  - DraCode.ServiceDefaults/Extensions.cs
shaped-by: [FEATURE-016, FEATURE-017, FEATURE-018, FEATURE-019, FEATURE-020, FEATURE-026, FEATURE-027, FEATURE-028, FEATURE-029, FEATURE-030, FEATURE-031, FEATURE-032, FEATURE-033, FEATURE-034, FEATURE-077, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Server hosting and the REST surface

## Purpose

This capability is the KoboldLair server process: how it is configured, starts, refuses to start, exposes its HTTP and WebSocket endpoints, runs its background work, reports telemetry, and stops without losing work. It also carries the core `/api/v1` resources (projects, specification, features, tasks, plans, workspace layouts) and the `/wyvern` command channel. The web client, the command-line agent, API clients and operators depend on it, and every other capability runs inside it.

## Requirements

### Requirement: Configuration sources and their order

The system SHALL read `appsettings.json`, the environment's own settings file, environment variables and command-line arguments, and then an optional `appsettings.local.json` whose values win over all of those. In the `Testing` environment `appsettings.local.json` is not read.

#### Scenario: Local file overrides an environment variable

- **Given** the environment is `Development`, `KoboldLair__ProjectsPath` is set, and `appsettings.local.json` also sets `KoboldLair:ProjectsPath`
- **When** the server starts normally (not as a daemon)
- **Then** the value from `appsettings.local.json` is used

#### Scenario: Testing ignores the local file

- **Given** the environment is `Testing` and an `appsettings.local.json` exists
- **When** the server starts
- **Then** the file has no effect, and the shipped `Testing` settings put projects in `./projects-test` and the database in `koboldlair-test.db`

### Requirement: Default server settings

The system SHALL ship with sign-in, the OAuth server, GitHub sign-in, the loopback bypass, rate limiting and the message queue off, planning, reflection, project verification and cost tracking on, no providers configured, projects in `./projects`, and a limit of 1 parallel agent of each type.

#### Scenario: Unmodified settings

- **Given** only the shipped `appsettings.json`
- **When** the server's configuration is read
- **Then** `Authentication:Jwt:Enabled` is false, `KoboldLair:Providers` is empty, `MaxParallelKobolds`, `MaxParallelDrakes`, `MaxParallelWyrms` and `MaxParallelWyverns` are 1, and all budgets are 0

#### Scenario: Stuck timeout differs when the setting is absent

- **Given** the shipped file sets `StuckKoboldTimeoutMinutes` to 60
- **When** a configuration has no such setting at all
- **Then** 30 minutes is used

### Requirement: Reflection settings are held to a valid range

The system SHALL correct out-of-range `KoboldLair:Reflection` values instead of refusing them: the confidence threshold is held to 1–100, the monitor interval to at least 5 seconds, and the stall count, no-progress minutes and file-write repetitions to at least 1.

#### Scenario: Interval too short

- **Given** `KoboldLair:Reflection:MonitorIntervalSeconds` is 1
- **When** the server starts
- **Then** the reasoning monitor runs every 5 seconds

### Requirement: A signing secret is required outside Development

The system SHALL refuse to start with sign-in on and no signing secret, except in the `Development` environment, where it uses a built-in public secret and logs a warning. The shipped secret setting is read from the `KOBOLDLAIR_JWT_SECRET` environment variable.

#### Scenario: Production without a secret

- **Given** the environment is `Production`, `Authentication:Jwt:Enabled` is true and `KOBOLDLAIR_JWT_SECRET` is unset
- **When** the server starts
- **Then** startup fails with a message naming `Authentication:Jwt:Secret` and asking for at least 32 characters

#### Scenario: Development without a secret

- **Given** the same settings in `Development`
- **When** the server starts
- **Then** it runs and warns that tokens are signed with the public development secret

### Requirement: OAuth and GitHub sign-in need token sign-in

The system SHALL refuse to start when `Authentication:OAuth:Enabled` or `Authentication:GitHub:Enabled` is true while `Authentication:Jwt:Enabled` is false.

#### Scenario: OAuth without JWT

- **Given** `Authentication:OAuth:Enabled` is true and `Authentication:Jwt:Enabled` is false
- **When** the server starts
- **Then** startup fails with an error saying that OAuth requires `Authentication:Jwt:Enabled`

### Requirement: The removed JSON backend is refused

The system SHALL refuse to start when `KoboldLair:Data:DefaultBackend` names anything but `SqLite` (any case), and say to use `KoboldLair:Data:Provider` instead.

#### Scenario: Old configuration

- **Given** `KoboldLair:Data:DefaultBackend` is `Json`
- **When** the server starts
- **Then** startup fails, and the message names `KoboldLair:Data:Provider` and the accepted databases

### Requirement: An open server beyond loopback refuses to serve

The system SHALL, with sign-in off and any bound address beyond loopback, answer requests with 503 and stop with exit code 1, unless `KoboldLair:Network:AllowOpenAccess` is true. A daemon is exempt from this rule.

#### Scenario: Bound to every interface

- **Given** sign-in is off, `AllowOpenAccess` is false and the server listens on `http://0.0.0.0:8080`
- **When** it finishes starting
- **Then** it logs a critical "Refusing to run" message naming the address and stops with exit code 1

#### Scenario: Open on purpose

- **Given** the same server with `KoboldLair:Network:AllowOpenAccess` set to true
- **When** it starts
- **Then** it serves requests and logs a warning

### Requirement: Cross-origin access follows sign-in

The system SHALL accept cross-origin browser requests from any origin while sign-in is off. With sign-in on it accepts only the origins in `KoboldLair:Network:ClientOrigins`; when that is empty, the origin of GitHub's post-login redirect if GitHub sign-in is on; and when neither gives one, loopback origins only, with a startup warning.

#### Scenario: Listed client origin

- **Given** sign-in is on and `ClientOrigins` is `https://app.example.com`
- **When** browsers call from `https://app.example.com` and from `https://other.example.com`
- **Then** only the first gets cross-origin permission

#### Scenario: Nothing configured

- **Given** sign-in is on, `ClientOrigins` is empty and GitHub sign-in is off
- **When** a page on `http://localhost:57088` calls the server
- **Then** it is allowed

### Requirement: The REST API exists only with sign-in on

The system SHALL offer the `/api/v1` resource routes only when `Authentication:Jwt:Enabled` is true, and SHALL require an authenticated caller for all of them.

#### Scenario: Sign-in off

- **Given** a server outside daemon mode with sign-in off
- **When** a client requests `GET /api/v1/projects`
- **Then** it gets 404

#### Scenario: No token

- **Given** sign-in is on and the loopback bypass is off
- **When** a client requests `GET /api/v1/projects` without a token
- **Then** it gets 401

### Requirement: Optional route groups follow configuration

The system SHALL offer the provider administration routes only when a provider master key is configured (`KoboldLair:ProviderConfig:MasterKey`, or the `KOBOLDLAIR_MASTER_KEY` environment variable when that setting is absent), and the service-account key routes only when the OAuth server is on. Both also need sign-in on.

#### Scenario: No master key

- **Given** sign-in is on and no master key is configured
- **When** an admin requests `GET /api/v1/providers`
- **Then** the route does not exist and the answer is 404

### Requirement: Each route asks for a permission

The system SHALL check a permission on every core resource route: `view_own` to read and for all layout routes, `manage_projects` to change projects, specifications, features, previews and task priority, and `execute_agents` to retry or cancel a task. The `*` permission satisfies any of them. A caller without it gets 403 naming the required permission.

#### Scenario: Missing permission

- **Given** a token that holds only `view_own`
- **When** it is used for `POST /api/v1/projects`
- **Then** the answer is 403 with `required` set to `manage_projects`

### Requirement: Callers see only their own projects

The system SHALL answer 404, not 403, when a caller asks for a project, task or plan that belongs to someone else, and SHALL let callers with `view_all` or `*` act on any owner's.

#### Scenario: Someone else's project

- **Given** project P is owned by another person
- **When** a caller without `view_all` requests `GET /api/v1/projects/P`
- **Then** the answer is 404, the same as for an unknown id

### Requirement: Caller identity can be read

The system SHALL return the caller's subject and permissions from `GET /api/v1/whoami` to a caller with `view_own`.

#### Scenario: Signed-in user

- **Given** a valid token whose subject is `github:42`
- **When** the client requests `GET /api/v1/whoami`
- **Then** it gets `userId` `github:42` and the list of permissions in the token

### Requirement: Listing projects

The system SHALL return the caller's own projects from `GET /api/v1/projects`, each with task counts for total, done, in progress and failed. `?scope=all` returns every project, but only to a caller who sees everything; for others it is ignored. In progress counts only tasks taken or being worked on by a Kobold, not ones waiting on a person.

#### Scenario: Admin asks for all

- **Given** an admin who owns one of three projects
- **When** they request `GET /api/v1/projects` and then `GET /api/v1/projects?scope=all`
- **Then** the first returns one project and the second returns three

#### Scenario: Ordinary user asks for all

- **Given** a caller without `view_all`
- **When** they pass `?scope=all`
- **Then** they still get only their own projects

### Requirement: Creating a project

The system SHALL create a project owned by the caller from `POST /api/v1/projects`, with its folder and its specification (empty when no content is sent), and answer 201 with its address. The lifecycle layer is on unless `lifecycleEnabled` is false.

#### Scenario: Name only

- **Given** no project has a matching name
- **When** a signed-in caller posts `{ "name": "Todo App" }`
- **Then** the answer is 201, the caller is the owner, and `lifecycleEnabled` is true

#### Scenario: Missing name

- **Given** a signed-in caller
- **When** they post a blank name
- **Then** the answer is 400 "name is required" and nothing is written to disk

### Requirement: Project names are unique across owners

The system SHALL refuse with 409 a new project whose name, or the folder name derived from it, matches an existing project of any owner, before anything is written.

#### Scenario: Same folder name

- **Given** another person owns a project named `my-app`
- **When** a caller creates `My App`
- **Then** the answer is 409, and the existing project's specification is unchanged

### Requirement: Changing a project's execution state

The system SHALL set a project to Running, Paused, Suspended or Cancelled with `PATCH /api/v1/projects/{id}/execution`, accepting the names in any case and refusing anything else, numbers included, with 400. Leaving Cancelled, or pausing or suspending a Completed or Failed project, is refused with 409.

#### Scenario: Cancelled is final

- **Given** a cancelled project
- **When** the owner sends `{ "state": "Running" }`
- **Then** the answer is 409 and the project stays cancelled

#### Scenario: Number instead of a name

- **Given** a running project
- **When** the owner sends `{ "state": "1" }`
- **Then** the answer is 400

### Requirement: Deleting a project

The system SHALL delete a project together with its folder through `DELETE /api/v1/projects/{id}` only when it is cancelled, answering 204, and otherwise refuse with 409.

#### Scenario: Not cancelled yet

- **Given** a running project
- **When** the owner deletes it
- **Then** the answer is 409 with the reason, and the project remains

### Requirement: Reading and replacing a specification

The system SHALL return a project's specification text and version, and replace the text with `PUT /api/v1/projects/{id}/specification`, returning the new version and content hash. A replacement marks an Analyzed, InProgress or Completed project for a new analysis. A project with no specification reads as empty text at version 0.

#### Scenario: Replaced while in progress

- **Given** a project whose status is InProgress
- **When** its owner puts new content
- **Then** the answer is 200 with a higher version, and the project's status becomes SpecificationModified

#### Scenario: No content

- **Given** any project of the caller
- **When** the request has no `content`
- **Then** the answer is 400 "content is required"

### Requirement: Managing features over REST

The system SHALL list, add and delete a project's features. A new feature needs a name and a description, starts as Draft and has priority `medium` unless one is given. Deleting removes a feature whatever its status. Changes to one project's features are made one at a time, so concurrent edits are all kept.

#### Scenario: Feature added

- **Given** a project with a specification
- **When** its owner posts a name and a description
- **Then** the answer is 201 and the feature is Draft with priority `medium`

#### Scenario: Unknown feature deleted

- **Given** a project without feature `F9`
- **When** its owner deletes `F9`
- **Then** the answer is 404

### Requirement: Switching pipeline agents for a project

The system SHALL switch one agent type (`wyvern`, `wyrm`, `drake` or `kobold`, any case) on or off for a project with `PATCH /api/v1/projects/{id}/agents/{type}`.

#### Scenario: Unknown agent type

- **Given** a project of the caller
- **When** they patch `/agents/planner` with `{ "enabled": false }`
- **Then** the answer is 400 listing the four accepted types

### Requirement: Switching the lifecycle layer for a project

The system SHALL switch a project's lifecycle layer, and whether KoboldLair commits its lifecycle files, with `PATCH /api/v1/projects/{id}/lifecycle`. Either field may be sent alone, and the answer carries both current values.

#### Scenario: Neither field sent

- **Given** a project of the caller
- **When** they send an empty object
- **Then** the answer is 400 "enabled or commit is required"

### Requirement: Preview routes report why a publish failed

The system SHALL let a project's owner read, publish, unpublish and keep its public preview under `/api/v1/projects/{id}/preview`, answering a publish with 409 when previews are not set up on the server and 422 when the folder is refused.

#### Scenario: Previews not set up

- **Given** a server with no preview path and domain configured
- **When** the owner posts to `/preview`
- **Then** the answer is 409 with the reason, and `GET /preview` shows `configured` as false

### Requirement: Reading tasks and plans

The system SHALL return a project's tasks, one task, a project's plan summaries, and one task's plan with its steps. A task carries its stored status, its lifecycle state, why it is blocked if it is, its error and its handoff note. `GET /api/v1/plans/{id}` takes the task's id.

#### Scenario: Task without a plan

- **Given** a task of the caller that has not been planned
- **When** they request `GET /api/v1/plans/{taskId}`
- **Then** the answer is 404

### Requirement: Acting on tasks over REST

The system SHALL retry only failed tasks, cancel only tasks that are not done, already cancelled or waiting on a person's decision, and change priority (low, normal, high or critical) only for tasks that are not done. A refused action answers 400 with the reason.

#### Scenario: Retry a failed task

- **Given** a failed task
- **When** a caller with `execute_agents` posts to `/api/v1/tasks/{id}/retry`
- **Then** the answer is 200 with status `Unassigned`, plus the finished status the project was reopened from, if any

#### Scenario: Retry a finished task

- **Given** a done task
- **When** the caller retries it
- **Then** the answer is 400 saying that only Failed tasks can be retried

### Requirement: Current workspace layout per person

The system SHALL store one current workspace layout per person, shared by all their projects, through `GET` and `PUT /api/v1/layouts/current`. It survives a restart and is null until first saved. A caller with no identity gets 403.

#### Scenario: First visit

- **Given** a person who has never saved a layout
- **When** they request `GET /api/v1/layouts/current`
- **Then** they get `{ "layout": null }`

### Requirement: Named workspace layouts

The system SHALL keep up to 50 named layouts per person, listed by name. Names are trimmed and must be 1 to 60 characters. Saving under a name already used replaces that layout. The literal name `current` addresses the current layout instead.

#### Scenario: Limit reached

- **Given** a person with 50 named layouts
- **When** they save one under a new name
- **Then** the answer is 409; saving over one of the 50 still works

#### Scenario: Delete a missing layout

- **Given** no layout named `wide`
- **When** the person deletes `wide`
- **Then** the answer is 404

### Requirement: Layout content limits

The system SHALL accept as a layout any JSON object of at most 16 KB (16,384 bytes), keep it as sent, and refuse anything else with 400.

#### Scenario: Not an object

- **Given** a signed-in person
- **When** they put a JSON array as a layout
- **Then** the answer is 400 "A layout is a JSON object."

#### Scenario: Too large

- **Given** a signed-in person
- **When** they put a 20 KB object
- **Then** the answer is 400 "A layout is at most 16 KB."

### Requirement: API description and docs page

The system SHALL serve the OpenAPI document at `/api/v1/openapi.json` and a browsable reference at `/api/v1/docs` without sign-in, whether or not sign-in is on. A daemon with sign-in off still asks for its own token.

#### Scenario: Anonymous reader

- **Given** a server outside daemon mode with sign-in on
- **When** a browser opens `/api/v1/docs` with no token
- **Then** the page is served

### Requirement: Status and health routes

The system SHALL answer `GET /` with `status` `running` and the WebSocket paths `/wyvern`, `/dragon` and `/kobold`, and SHALL offer `/health` and `/alive` only in the `Development` environment.

#### Scenario: Production probe

- **Given** the environment is `Production` and the server may serve requests
- **When** a monitor requests `/` and `/health`
- **Then** `/` answers 200 and `/health` answers 404

### Requirement: WebSocket endpoints require sign-in when it is on

The system SHALL accept WebSocket connections on `/wyvern`, `/dragon` and `/kobold` with a 30-second keep-alive. With sign-in on, the caller must be authenticated, by a token in the `?token=` query for example, or the upgrade is refused with 401. An ordinary HTTP request to these paths never opens a socket.

#### Scenario: Anonymous upgrade

- **Given** sign-in is on and the loopback bypass is off
- **When** a client opens `/dragon` without a token
- **Then** the upgrade is refused with 401 and no socket is opened

### Requirement: WebSocket message size cap

The system SHALL limit an incoming WebSocket message to `KoboldLair:WebSocket:MaxMessageBytes`, 4,194,304 by default, and close the socket with "message too big" on a larger one without processing it. The setting must be between 16 KiB (16,384) and 16 MiB (16,777,216).

#### Scenario: Oversized message

- **Given** the default cap
- **When** a client sends a 5 MiB message on `/wyvern`
- **Then** the socket is closed with the "message too big" status and the message is never parsed

#### Scenario: Cap out of range

- **Given** `MaxMessageBytes` is 1024
- **When** the server starts
- **Then** startup fails with a message stating the allowed range

### Requirement: Commands on the /wyvern socket

The system SHALL answer `ping` with `pong`, and run commands sent as `{ type, id, command, data }`, each reply carrying the request's id. Commands cover hierarchy and statistics, provider and project configuration, analysis retry, cancelling a Dragon request, the implementation summary, metrics and comparison. An unknown command gets an error reply with the same id.

#### Scenario: Statistics

- **Given** an open `/wyvern` socket
- **When** the client sends `{ "type": "command", "id": 7, "command": "get_stats" }`
- **Then** it gets a reply of type `response` with id 7 and the statistics

#### Scenario: Unknown command

- **Given** an open socket
- **When** the client sends command `nope` with id 8
- **Then** it gets a reply of type `error` with id 8 and "Unknown command: nope"

### Requirement: Any connected caller may run /wyvern commands

The system SHALL run every `/wyvern` command for any caller allowed to open the socket, without checking a permission or project ownership. Only `cancel_dragon_request` looks at who sent it.

#### Scenario: Ordinary user lists projects

- **Given** sign-in is on and a signed-in user without `view_all`
- **When** they send `get_projects`
- **Then** the reply holds every project on the server, other people's included

### Requirement: Unexpected command errors are not exposed

The system SHALL send a command's expected error to the client as written, and report an unexpected one only as "failed unexpectedly" with an 8-character reference. The server log carries the full error under the same reference.

#### Scenario: Internal failure

- **Given** a command whose handling throws a database error
- **When** a client runs it
- **Then** the reply names the command and a reference such as `1A2B3C4D`, without the database error's text

### Requirement: A message to a closed socket is dropped

The system SHALL treat a WebSocket send that cannot be delivered as undelivered, recording it at debug level, rather than failing the work that produced it.

#### Scenario: Client gone

- **Given** a client whose `/kobold` connection has closed
- **When** the server has another frame for it
- **Then** the frame is not sent and no error is raised by the send

### Requirement: A pre-database projects file is imported once

The system SHALL, on the first start that finds a `projects.json` in the projects folder, copy its projects and tasks into a SQLite database and leave a marker file beside it (`koboldlair.db.migrated` by default), after which the file is never imported again. Single projects that fail are logged and do not stop the import or the marker.

#### Scenario: Second start

- **Given** the marker file exists
- **When** the server starts with `projects.json` still present
- **Then** nothing is imported

#### Scenario: Visible after a restart

- **Given** the default database and a first start that imported three projects
- **When** the project list is read before and after restarting the server
- **Then** the projects are missing from the first run's list and present after the restart

### Requirement: Existing projects are prepared at startup

The system SHALL, before serving, fill in missing agent settings of existing projects, move a project that holds granted external paths in `workspace` mode to `relaxed`, and clear stale git worktree records in each project's repository. A project whose cleanup fails is logged and does not stop startup.

#### Scenario: Crash left a worktree record

- **Given** a project whose repository lists a worktree folder that no longer exists
- **When** the server starts
- **Then** the stale record is removed

### Requirement: Missing command sandbox is announced

The system SHALL log a warning at startup when bubblewrap is not available: that commands run unsandboxed with a clean environment only, or, with `KoboldLair:Security:RequireCommandSandbox` on, that commands will be refused. Startup continues either way.

#### Scenario: Windows server

- **Given** a Windows server with `RequireCommandSandbox` off
- **When** it starts
- **Then** it warns that commands are not sandboxed and names the setting that would refuse them

### Requirement: Background work intervals

The system SHALL run its pipeline unattended: task execution and project verification every 30 seconds, pre-analysis and analysis every 60 seconds, failure recovery every 5 minutes, and preview reminders every hour. Drake monitoring follows `Limits:MonitoringIntervalSeconds` (60) and the reasoning monitor follows `Reflection:MonitorIntervalSeconds` (45).

#### Scenario: Monitoring interval changed

- **Given** `KoboldLair:Limits:MonitoringIntervalSeconds` is 120
- **When** the server runs
- **Then** stuck Kobolds are looked for every 120 seconds, while task execution still runs every 30

### Requirement: Shutdown has a time budget

The system SHALL allow `KoboldLair:Shutdown:TimeoutSeconds` for stopping, 30 seconds when it is unset, zero or negative, and let running work end before the final save.

#### Scenario: Invalid value

- **Given** the setting is 0
- **When** the server is stopped
- **Then** it has 30 seconds to finish

### Requirement: Unsaved state is written on shutdown

The system SHALL, after its background work has stopped, save pending task files, shared planning contexts, notifications, run records and the provider circuit breaker's state, in that order. If time runs out or a save fails, it logs that, skips the saves still to come and exits.

#### Scenario: Normal stop

- **Given** a task change made less than two seconds ago and not yet written
- **When** the server is stopped
- **Then** the task file holds the change after the server has exited

#### Scenario: Out of time

- **Given** saving task files takes longer than the time left
- **When** the budget ends
- **Then** the server logs "Shutdown timeout reached before everything was saved" and stops

### Requirement: Telemetry

The system SHALL record traces for incoming and outgoing HTTP and for the Birko and DraCode sources, and metrics for HTTP, the runtime and Birko. It exports them only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Requests to `/health` and `/alive` are not traced.

#### Scenario: No collector

- **Given** `OTEL_EXPORTER_OTLP_ENDPOINT` is unset
- **When** the server handles requests
- **Then** nothing is exported and requests work as usual

### Requirement: Development dashboard host

The system SHALL offer an Aspire host that lists the KoboldLair server and web client, both in the `Development` environment, and starts neither until a person starts it from the dashboard. The client is given a reference to the server.

#### Scenario: Host started

- **Given** a developer runs `dotnet run --project DraCode.AppHost`
- **When** the dashboard opens
- **Then** both services are listed and stopped
