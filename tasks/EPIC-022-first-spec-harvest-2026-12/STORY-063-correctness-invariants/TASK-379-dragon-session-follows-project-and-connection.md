---
id: TASK-379
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-24, SH-26, SH-23, SH-30, SH-31]
pr: null
github-issue: null
jira-key: null
---

# A Dragon session loses its conversation, stream or context

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-24 (P2).** In an opened project, creating a spec whose name matches another project (or registering an import) silently moves the session and saves this conversation over the other project's.
  - Where: `DraCode.KoboldLair.Server/Services/DragonService.cs:894`
  - When: With project A open, asking Dragon to import a codebase, or Sage calling create with the name of another of the person's projects.
  - Fix: In a workspace leave the folder alone and offer the switch, as OnProjectLoadedAsync does; route every folder change through one method.
- **SH-26 (P2).** After a reconnect the client gets no streamed text or progress: agent callbacks still hold the old socket.
  - Where: `DraCode.KoboldLair.Server/Services/DragonService.cs:505`
  - When: The dock's connection drops and resumes its session (network blip, laptop sleep): from then on replies show no streamed text or progress, only the final message.
  - Fix: Have the callbacks look up the session's current socket in _sessionWebSockets.
- **SH-23 (P3).** First project load from the chat overwrites the project's saved conversation.
  - Where: `DraCode.KoboldLair.Server/Services/DragonService.cs:1063`
  - When: A client of its own on /dragon that chats without selecting anything and has Dragon load a project with a saved conversation.
  - Needs: A /dragon client other than the web client
  - Fix: On a first load outside home, put the saved history before the session's messages.
- **SH-30 (P3).** Pending project notifications are practically never sent on connect.
  - Where: `DraCode.KoboldLair.Server/Services/DragonService.cs:2123`
  - When: A notification such as feature_branch_ready raised while nobody was connected is never told in the Dragon chat.
  - Fix: Call it after select_project (and have the dock show it), or delete it and rely on the bell.
- **SH-31 (P3).** reload drops the opened project's file context.
  - Where: `DraCode.KoboldLair.Server/Services/DragonService.cs:2267`
  - When: A client sends reload while a project with no outside folders is open.
  - Needs: A /dragon client that sends reload (the web client does not)
  - Fix: Apply the current project's context again after CreateSessionAgents.

## Acceptance criteria

- [x] SH-24 no longer happens
- [x] SH-26 no longer happens
- [x] SH-23 no longer happens
- [x] SH-30 no longer happens
- [x] SH-31 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

- SH-24, SH-23: every change of a session's folder outside `select_project` / `select_home` goes through
  `OnProjectLoadedAsync`: a workspace stays and is offered the switch, a chat takes up the project's saved conversation
  (before what was said, when it is the chat's first project).
- SH-26: agent callbacks and a running request send to the session's connection of the moment, and an old connection's end no
  longer removes the new one.
- SH-30: sent after `select_project` and a resume, shown as a line in the dock. They stay unread: marking them read on opening
  would take a feature waiting for its merge out of Needs you.
- SH-31: a reload puts Dragon back in the open project's folder.
