---
area: requirements-chat
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Models/Dragon/DragonRequest.cs
  - DraCode.KoboldLair.Server/Services/CommandHandlers/OperationsCommandHandler.cs
  - DraCode.KoboldLair.Server/Services/DragonReceiptPayload.cs
  - DraCode.KoboldLair.Server/Services/DragonRequestQueue.cs
  - DraCode.KoboldLair.Server/Services/DragonService.cs
  - DraCode.KoboldLair/Agents/DragonAgent.cs
  - DraCode.KoboldLair/Agents/SubAgents/KeeperAgent.cs
  - DraCode.KoboldLair/Agents/SubAgents/SageAgent.cs
  - DraCode.KoboldLair/Agents/SubAgents/SeekerAgent.cs
  - DraCode.KoboldLair/Agents/SubAgents/SentinelAgent.cs
  - DraCode.KoboldLair/Agents/SubAgents/WardenAgent.cs
  - DraCode.KoboldLair/Agents/Tools/AgentStatusTool.cs
  - DraCode.KoboldLair/Agents/Tools/DelegateToCouncilTool.cs
  - DraCode.KoboldLair/Agents/Tools/ListProjectsTool.cs
  - DraCode.KoboldLair/Agents/Tools/ProjectProgressTool.cs
  - DraCode.KoboldLair/Agents/Tools/ViewTaskDetailsTool.cs
  - DraCode.KoboldLair/Agents/Tools/ViewWorkspaceTool.cs
  - DraCode.KoboldLair/Data/Entities/DragonHistoryEntity.cs
  - DraCode.KoboldLair/Data/Repositories/Sql/SqlHistoryRepository.cs
  - DraCode.KoboldLair/Models/Agents/DragonMessage.cs
  - DraCode.KoboldLair/Models/Agents/DragonStatistics.cs
  - DraCode.KoboldLair/Services/TurnReceipt.cs
shaped-by: [FEATURE-018, FEATURE-019, FEATURE-026, FEATURE-027, FEATURE-029, FEATURE-030, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Requirements chat (Dragon and its council)

## Purpose

This capability is the conversation through which a person tells KoboldLair what to build and steers what is being built. The person talks to one agent, Dragon, over the `/dragon` WebSocket; Dragon hands the work to five specialists (Sage, Seeker, Sentinel, Warden, Keeper) and answers. The web client and any other chat client depend on it, and the project pipeline depends on it for new specifications, which it registers as projects.

## Requirements

### Requirement: Session start

The system SHALL create a new Dragon session for a `/dragon` connection that names no session, and SHALL wait for the client's `client_ready` before it sends Dragon's welcome as a `dragon_message`.

#### Scenario: First client_ready

- **Given** a new connection with no `sessionId`
- **When** the client sends `{ "type": "client_ready" }`
- **Then** Dragon writes a welcome, sent as `dragon_message`

#### Scenario: A later client_ready

- **Given** a session whose welcome was already sent
- **When** the client sends `client_ready` again
- **Then** no new welcome is sent and nothing reaches Dragon; only the open decisions are sent

#### Scenario: The welcome fails

- **Given** a model provider that cannot be reached
- **When** the welcome is being written
- **Then** the client gets an `error` with `errorType` `llm_connection`; any other exception gives `startup_error`

### Requirement: Dragon that cannot start

The system SHALL answer a connection whose agents cannot be created with an `error` of `errorType` `configuration` and the text "Dragon could not start: " plus the reason, and then close the socket.

#### Scenario: No usable provider

- **Given** no provider can be resolved for Dragon
- **When** a client connects to `/dragon`
- **Then** it receives the `configuration` error and the socket closes with status `InternalServerError`

### Requirement: Session resume

The system SHALL resume a session named by `?sessionId=` when it still exists and was active within the last 10 minutes, answering `session_resumed` with the message count and then sending every kept message again marked `isReplay`.

#### Scenario: Reconnect within the time limit

- **Given** a session whose connection dropped 2 minutes ago
- **When** the client connects with that `sessionId`
- **Then** it gets `session_resumed` followed by the kept messages in order, each with `isReplay: true`

#### Scenario: Unknown session

- **Given** a `sessionId` the server does not hold, for example after a restart
- **When** the client connects with it
- **Then** it gets `session_not_found` with `reason` `not_found` and a `newSessionId`, and goes on in a new session

### Requirement: Session expiry

The system SHALL remove a session that has received no message for more than 10 minutes, checking once a minute, and SHALL drop its waiting messages and stop its running reply without sending anything more for it.

#### Scenario: Idle session with a running reply

- **Given** a session whose last received message is over 10 minutes old and whose reply is still running
- **When** the cleanup runs
- **Then** the session is gone and the reply is cancelled, with no error or reply sent

### Requirement: Keep-alive ping

The system SHALL answer a message whose `type`, or `action` when there is no `type`, is `ping` with `{ "type": "pong" }`, and SHALL count it as session activity.

#### Scenario: Ping

- **Given** an open session
- **When** the client sends `{ "action": "ping" }`
- **Then** it gets `pong`, and the 10-minute inactivity time starts again

### Requirement: One reply at a time per session

The system SHALL answer a session's messages one at a time in the order they came. A message sent while Dragon is still answering SHALL wait for that answer to end and SHALL NOT cancel it.

#### Scenario: Two messages in a row

- **Given** Dragon is answering message A
- **When** the person sends message B
- **Then** A is answered in full first, and B is taken up after it

### Requirement: Concurrent replies across sessions

The system SHALL run replies of different sessions side by side, at most `MaxConcurrentDragonRequests` at once in the whole server (default 5); further ones wait.

#### Scenario: Sixth session

- **Given** the default limit and five sessions with a running reply
- **When** a sixth session sends a message
- **Then** its reply starts when one of the five ends

### Requirement: Reply progress messages

The system SHALL tell the client how a reply is going: `dragon_typing` when the message is accepted, `dragon_status` with `thinking` when it starts, `dragon_stream` for each streamed piece of Dragon's text, `dragon_thinking` for tool calls and model rounds naming the active agent, and a last `dragon_status` of `complete` or `error`.

#### Scenario: A reply that asks Sage

- **Given** an open session
- **When** Dragon delegates to Sage while answering
- **Then** the client gets a `dragon_thinking` whose `description` is "Consulting Sage (specifications)...", later `dragon_message`, then `dragon_status` `complete`

#### Scenario: Council text is not streamed

- **Given** a council member is writing its answer
- **When** its text arrives in pieces
- **Then** no `dragon_stream` is sent for it

### Requirement: Reply failure

The system SHALL report a reply that ends in an exception as an `error` carrying the request id, followed by `dragon_status` `error`: `errorType` `llm_connection` for a failed connection to the provider, and `general` for anything else that is not a timeout or a cancellation.

#### Scenario: Provider unreachable

- **Given** the provider's request throws an HTTP error
- **When** the person's message is processed
- **Then** the client gets `error` with `errorType` `llm_connection` and "Failed to connect to LLM provider: ..."

### Requirement: Reply time limit

The system SHALL stop a reply that runs longer than `KoboldLair:Limits:DragonRequestTimeoutSeconds` (default 600; 0 or less means no limit) and send an `error` with `errorType` `timeout`, saying it ran past its limit, with the receipt of what its tools did.

#### Scenario: Default limit reached

- **Given** the default setting and a reply that has run 600 seconds
- **When** the limit passes
- **Then** its model call and tools are cancelled and the person reads that the reply "ran past its time limit (10 min) and was stopped"

### Requirement: Stopping a running reply

The system SHALL stop the session's running reply on `stop_reply` and keep the turn as the person's message and the note "Stopped by you before answering.", sent as `dragon_message` with `stopped: true` and the receipt of what already ran. Messages waiting behind it SHALL be answered next.

#### Scenario: Stop with a message waiting

- **Given** a running reply and one message waiting
- **When** the client sends `stop_reply`
- **Then** the note is sent and saved, `dragon_status` `complete` says "Stopped", and the waiting message is then answered

#### Scenario: Nothing is running

- **Given** no running reply
- **When** the client sends `stop_reply`
- **Then** nothing is sent

### Requirement: Cancel command

The system SHALL, on the `/wyvern` command `cancel_dragon_request { sessionId }`, drop the session's waiting messages and stop its running reply, only for the session's owner or an administrator. Anyone else SHALL get the same answer as when nothing is running.

#### Scenario: The owner cancels

- **Given** the caller owns a session with a running reply
- **When** it sends `cancel_dragon_request`
- **Then** the reply is stopped and the answer has `success: true`

#### Scenario: Someone else cancels

- **Given** a session owned by another user and a caller who is no administrator
- **When** the caller sends `cancel_dragon_request` for it
- **Then** the answer has `success: false` and "No active request found for session ...", and the reply goes on

#### Scenario: No session named

- **Given** a request without `sessionId`
- **When** it is handled
- **Then** it is refused with "sessionId is required for cancel_dragon_request"

### Requirement: Queue at shutdown

The system SHALL, when the chat service is disposed, cancel every waiting and running reply and send nothing more about them on their sockets.

#### Scenario: Server stops during a reply

- **Given** a running reply
- **When** the server stops
- **Then** the reply is cancelled and the client gets neither a reply nor an error message for it

### Requirement: Receipt under each reply

The system SHALL send with each Dragon reply a `receipt` with `summary`, `changes` and `failed`, built from the tools Dragon and its council ran in that turn and never from the reply's text. With no change and no failure the summary SHALL be "Nothing was changed."

#### Scenario: A feature was added

- **Given** Sage ran `manage_feature` with action `create` in the turn
- **When** the reply is sent
- **Then** its receipt's summary starts "Changed: Sage: manage_feature create" and names the target

#### Scenario: A refused change

- **Given** a changing tool whose result starts with "Error"
- **When** the receipt is built
- **Then** the call is listed under `failed`, not `changes`

#### Scenario: An unclassified tool

- **Given** a tool that is in none of the receipt's lists
- **When** it runs
- **Then** it is reported as a change

### Requirement: Sources under each reply

The system SHALL attach to a reply the output of the read-only tools the turn used, as `sources` with agent, tool, output and `truncated`, each output cut at 12,000 characters. Failed reads, delegation, `read_file` and `list_files` SHALL NOT be listed.

#### Scenario: A long report

- **Given** `project_progress` returned 15,000 characters
- **When** the reply is sent
- **Then** `sources` holds its first 12,000 characters with `truncated: true`

### Requirement: Opening a project

The system SHALL, on `select_project { projectId }`, make that project's saved conversation the session's history and Dragon's context, point Dragon at the project's folder, answer `project_selected`, and replay the conversation. A running or waiting reply SHALL be waited for first, for up to 5 minutes. The welcome SHALL NOT be sent after it.

#### Scenario: Project with a saved conversation

- **Given** a project of the caller with 12 saved messages
- **When** the client selects it
- **Then** it gets `project_selected` with `messageCount` 12 and then the 12 messages marked `isReplay`

#### Scenario: Someone else's project

- **Given** the id of a project the caller cannot see
- **When** the client selects it
- **Then** it gets `error` with `errorType` `project_not_found` and the session stays as it was

### Requirement: Home conversation

The system SHALL, on `select_home`, switch the session to the user's own conversation, which belongs to no project, answer `home_selected` and replay it. An empty one SHALL start with Dragon's welcome. While at home every message SHALL be saved to that conversation, even after the chat creates a project.

#### Scenario: First visit home

- **Given** a user with no home conversation
- **When** the client sends `select_home`
- **Then** it gets `home_selected` with `messageCount` 0 and then a welcome

#### Scenario: A project is created from home

- **Given** a session at home
- **When** Dragon creates a specification there
- **Then** the conversation goes on being saved under the user, not under the new project

### Requirement: Project loaded from the chat in an opened project

The system SHALL keep the session on the project the client opened when Dragon loads another project's specification from the chat, and SHALL send `project_switch_offered` with that project's id and name when the caller can see it.

#### Scenario: Another project is mentioned

- **Given** the client opened project A
- **When** Dragon loads project B's specification
- **Then** the session stays on A with its conversation, and the client gets `project_switch_offered` for B

### Requirement: Project switch by the chat

The system SHALL, in a session that is at no opened project and not at home, move to a project whose specification Dragon loads. When the session was already on another project, the history SHALL become the new project's saved one, and after the reply Dragon's context SHALL be rebuilt from it alone.

#### Scenario: From one project to another

- **Given** such a session on project A
- **When** Dragon loads project B, which has a saved conversation
- **Then** Dragon is told how many messages there were and the last three user topics, and A's exchange is not in its context after the reply

### Requirement: Saved conversations

The system SHALL save the session's messages, the person's and Dragon's, after each one, per project folder or per user for the home conversation, in the `dragon_history` table, so they survive a restart. A Dragon reply SHALL be saved before it is sent.

#### Scenario: Server restart

- **Given** a project with a saved conversation
- **When** the server restarts and the client selects the project
- **Then** the conversation is replayed and Dragon continues from it

#### Scenario: The client left during a reply

- **Given** a reply is running and its connection is closed
- **When** the reply ends within the session's lifetime
- **Then** it is not delivered on the new connection by itself, but it is in the saved conversation

### Requirement: Conversation length

The system SHALL keep at most the newest 100 messages of a conversation, in the session and in what it saves.

#### Scenario: Message 101

- **Given** a conversation of 100 messages
- **When** another is added
- **Then** the oldest one is dropped, in the saved copy too

### Requirement: Restored model context

The system SHALL rebuild Dragon's context from a saved conversation using only the user's and Dragon's messages, starting with a user message, joining consecutive messages of one side, and leaving out a trailing user message that has no reply.

#### Scenario: Unanswered last message

- **Given** a saved conversation that ends with a user message
- **When** its project is selected
- **Then** the message is replayed to the client but is not in Dragon's context

### Requirement: Clearing the conversation

The system SHALL, on `clear_context`, empty Dragon's context and the session's history and answer `context_cleared`. The saved conversation of the current project or home SHALL be overwritten with the cleared one.

#### Scenario: Clear in a project

- **Given** an opened project with saved messages
- **When** the client sends `clear_context`
- **Then** it gets "Conversation context cleared." and the earlier messages are no longer saved

### Requirement: Reloading the council

The system SHALL, on `reload`, create Dragon and its council anew, empty the session's history, and answer `dragon_reloaded` with a fresh welcome. A `provider` in the message SHALL become Dragon's provider for the whole server and be saved in the user settings.

#### Scenario: Reload on another provider

- **Given** an enabled provider that is compatible with Dragon
- **When** the client sends `reload` with its name
- **Then** the new agents use it, and so do sessions started later

#### Scenario: Unknown provider

- **Given** a provider name the server does not have
- **When** the client sends `reload` with it
- **Then** it gets an `error` starting "Failed to reload:" and the old agents stay

### Requirement: Registering a new specification

The system SHALL, after a reply was delivered, look for the newest `specification.md` in a folder directly under the projects path that was written since the message was queued. It SHALL link it to the project that owns the folder, else register a new project owned by the session's user, and send `specification_created` with its `projectId`.

#### Scenario: New project

- **Given** Sage wrote `specification.md` in a folder with no project
- **When** the reply is delivered
- **Then** a project is registered for the user with the lifecycle layer as they answered, on when no answer is stored, and `specification_created` is sent

#### Scenario: Reply not delivered

- **Given** the connection closed before the reply was sent
- **When** the reply ends
- **Then** this check does not run and no project is registered for the new specification

### Requirement: Folder for a new specification

The system SHALL put a new specification in the session's current project folder when that folder has no specification yet or its project has the same name; else in the folder of an existing project whose name matches, a partial match included; else in a new folder named after the project.

#### Scenario: Imported project waiting for its specification

- **Given** a session on an imported project whose folder has no `specification.md`
- **When** Sage creates a specification under any name
- **Then** it goes into that project's folder

#### Scenario: A new name

- **Given** no project whose name matches
- **When** Sage creates the specification "Todo App"
- **Then** the folder `todo-app` is created under the projects path

### Requirement: Council delegation

The system SHALL let Dragon hand a task to `sage`, `seeker`, `sentinel`, `warden` or `keeper`. The member SHALL work from the task text alone, without the chat's history or its own earlier tasks, and its answer SHALL go back to Dragon.

#### Scenario: Unknown member

- **Given** Dragon names a member that does not exist
- **When** the delegation runs
- **Then** the result is "Error: Unknown council member" with the five valid names

#### Scenario: The member fails

- **Given** a member whose run throws an error
- **When** Dragon waits for it
- **Then** Dragon gets "Error from <member>: <reason>" and the reply goes on

#### Scenario: The reply is stopped

- **Given** a member is at work
- **When** the reply is cancelled
- **Then** the member's run is cancelled with it

### Requirement: Council turn limits

The system SHALL limit model turns per run: 25 for a Dragon reply, 15 for the welcome, 15 for a Sage task, and 10 for a task of Seeker, Sentinel, Warden or Keeper.

#### Scenario: Warden runs out of turns

- **Given** Warden's tenth turn ends in tool calls
- **When** those tools have run
- **Then** the run ends and Dragon gets the text of Warden's last turn, or "Task completed." when it has none

### Requirement: Division of council tools

The system SHALL give each member only its own tools: Sage specifications, features and approval; Seeker scanning and importing projects; Sentinel git status, diff, commit and merge; Warden the running work, retries, execution state, decisions, notifications and verification; Keeper agent settings, providers, external paths, costs, lifecycle layer, decision gate, preview, reset and deletion.

#### Scenario: Deleting a project

- **Given** the person asks to delete a cancelled project
- **When** Dragon delegates it
- **Then** only Keeper holds `delete_project`; Warden can cancel or pause a project but not delete it

#### Scenario: Dragon's own tools

- **Given** Dragon itself
- **When** it answers without its council
- **Then** it has only `list_projects`, `delegate_to_council`, `read_file` and `list_files`

### Requirement: Projects a session can see

The system SHALL limit project selection, project listing, decision cards and switch offers in a session to projects owned by its user; an administrator SHALL see every project. With no signed-in user the session SHALL belong to the local owner `00000000-0000-0000-0000-000000000000`, who is an administrator.

#### Scenario: Ordinary user

- **Given** a user who owns two of five projects
- **When** Dragon lists the projects
- **Then** only the two are shown

### Requirement: Project list

The system SHALL answer Dragon's `list_projects` with a table of status, name, execution state, features, git and last update, newest update first, and SHALL name every project with allowed external paths and those paths.

#### Scenario: No projects

- **Given** a user with no visible project
- **When** `list_projects` runs
- **Then** the answer starts "No projects found."

#### Scenario: Feature counts

- **Given** a project whose `specification.features.json` is in the current format, an object holding a `features` list
- **When** the list is made
- **Then** its feature count shows 0

### Requirement: External paths in the chat

The system SHALL let Dragon's file tools read the opened project's folder and its allowed external paths, and SHALL put the current project's allowed external paths in front of each task given to Seeker. Going home SHALL take the external paths away again.

#### Scenario: A path is granted during the chat

- **Given** a session on a project
- **When** Keeper adds an external path to that project
- **Then** Dragon's file tools can read it at once

#### Scenario: Next project has none

- **Given** a session on a project with an external path
- **When** the client selects a project that has none
- **Then** the earlier project's path stays readable for Dragon until it goes home or its paths are replaced

### Requirement: Open decisions on connect

The system SHALL, on every `client_ready`, send each open decision of the caller's projects as a `project_notification` with `notificationType` `decision_required`, and SHALL NOT add those cards to the conversation.

#### Scenario: Unanswered question

- **Given** a question left unanswered in an earlier session
- **When** the client connects and sends `client_ready`
- **Then** the card is sent again

### Requirement: Answering a decision in the chat

The system SHALL take `answer_decision { decisionId, answer }` without holding up the session's other messages and reply `decision_answer_result` with the outcome and a message. A missing id or answer SHALL give `InvalidAnswer`.

#### Scenario: Empty answer

- **Given** an open decision
- **When** the client sends `answer_decision` with a blank `answer`
- **Then** the result is `InvalidAnswer` with "Give both decisionId and answer."

#### Scenario: Applying it fails

- **Given** an answer whose handling throws an error
- **When** it is processed
- **Then** the result is `Failed` with "The answer could not be applied; try again."

### Requirement: Live project notifications

The system SHALL push a new project notification to open sessions as `project_notification`: a decision required or resolved to every session whose user can see the project, any other kind only to sessions currently on that project.

#### Scenario: Decision for another project

- **Given** a session on project A whose user also owns project B
- **When** a decision is needed in B
- **Then** the session gets its card

#### Scenario: Other news from another project

- **Given** the same session
- **When** a feature branch of B becomes ready
- **Then** the session gets nothing

### Requirement: Running agents report

The system SHALL answer `agent_status` with the projects that have a supervisor or an active worker (`list`), one project's supervisors and workers with their tasks and durations (`project`), or server-wide counts (`summary`).

#### Scenario: Nothing runs

- **Given** no supervisor and no active worker
- **When** `agent_status` runs with `list`
- **Then** the answer is "No running agents. All projects idle."

#### Scenario: Project not named

- **Given** action `project` without a `project`
- **When** it runs
- **Then** it is refused with "Error: 'project' parameter is required"

### Requirement: Progress report

The system SHALL answer `project_progress` `overview` with one project's completion percentage, task counts by state, blocked tasks, success rate, breakdown by priority and area, and timeline, and `all` with one row per project on the server and totals. The success rate SHALL be done tasks over done plus failed.

#### Scenario: Not yet approved

- **Given** a project in Prototype status with no tasks
- **When** its overview is asked for
- **Then** the answer says it is not approved yet and names `approve_specification` as the next step

#### Scenario: Commit failed

- **Given** a task finished but not committed
- **When** the overview is made
- **Then** it lists the task under "completed but git commit failed"

### Requirement: Source of task figures

The system SHALL take a project's tasks in `project_progress` and `view_task_details` from its live supervisors, and only when those hold no task at all from the project's saved task files.

#### Scenario: No supervisor is loaded

- **Given** a project with saved tasks and no live supervisor
- **When** its tasks are listed
- **Then** they come from the task files

#### Scenario: One area still at work

- **Given** a project with one area loaded and another finished and unloaded
- **When** its overall progress is reported
- **Then** only the loaded area's tasks are counted

### Requirement: Task details

The system SHALL answer `view_task_details` with a project's tasks (`list`, optionally filtered by `todo`, `in_progress`, `verify`, `done`, `failed`, `cancelled` or `blocked`), one task with its error, retries, output files, commit and handoff note (`detail`), or its plan's steps (`plan`). A task id MAY be given by its first characters.

#### Scenario: Failed task

- **Given** a failed task
- **When** its detail is asked for
- **Then** the answer gives the error category, message, retry count and next retry time when there is one

#### Scenario: No task id

- **Given** action `plan` without `task_id`
- **When** it runs
- **Then** it is refused with "Error: 'task_id' is required for the 'plan' action."

### Requirement: Workspace browsing

The system SHALL answer `view_workspace` with a project folder's file tree (`tree`, depth 3 by default, limited to 1 to 6), file counts and sizes by type (`stats`), or the 20 most recently changed files (`recent`). The tree SHALL leave out `.git`, `node_modules`, `bin`, `obj` and `.vs`, and cut a folder's list once 100 files were shown.

#### Scenario: Depth too large

- **Given** a request with `depth` 20
- **When** the tree is built
- **Then** depth 6 is used

#### Scenario: Folder missing

- **Given** a project whose folder does not exist
- **When** its workspace is browsed
- **Then** the answer says the workspace directory does not exist yet

### Requirement: Retry analysis command

The system SHALL, on the `/wyvern` command `retry_analysis { projectId }`, return a Failed project to New, clear its error message, and stop its supervisors. A project in any other status SHALL be refused.

#### Scenario: Project is not failed

- **Given** a project in status InProgress
- **When** the command is sent
- **Then** it is refused with "Cannot retry analysis - project status is InProgress, not Failed"

### Requirement: Implementation summary command

The system SHALL answer the `/wyvern` command `get_implementation_summary { projectId }` with the project's `implementation-summary.json`, or with `exists: false` and a message when there is none or it cannot be read.

#### Scenario: No summary yet

- **Given** a project without that file
- **When** the command is sent
- **Then** the answer has `exists: false` and "No implementation summary found."

#### Scenario: Unknown project

- **Given** an id no project has
- **When** the command is sent
- **Then** it is refused with "Project not found: <id>"
