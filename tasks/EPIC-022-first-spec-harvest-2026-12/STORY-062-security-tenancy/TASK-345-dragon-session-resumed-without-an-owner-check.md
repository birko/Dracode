---
id: TASK-345
parent: STORY-062
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-20]
pr: 279
github-issue: null
jira-key: null
---

# A Dragon session can be resumed by anyone who has its id

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-20.** `DraCode.KoboldLair.Server/Services/DragonService.cs:427`. User B connects to /dragon?sessionId=<A's live
  session id>. The branch only checks LastActivity, then sets OwnerSub/IsAdmin to B and replays A's whole
  conversation. Needs A's GUID session id, but MayControlSession shows sessions are meant to be per owner.

## Acceptance criteria

- [x] Resuming another person's session answers `session_not_found` and changes nothing about it
- [x] The owner can still resume; an admin cannot (changed in the fix: the session may still be open in its owner's
      browser, and would run there with the admin's permissions)
- [x] Tests: owner, other user, admin

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-345` — leave empty until then._
