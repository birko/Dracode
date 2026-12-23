---
id: TASK-346
parent: STORY-062
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P0
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-135]
pr: 275
github-issue: null
jira-key: null
---

# A project run never checks that the caller owns the project

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-135.** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:369`. ProjectRunModeHandler.StartAsync
  receives the caller but never reads it; EnsureRunnable checks only ids, existence and execution state. User B posts
  { mode: project, projectId: <A's project>, taskId } to POST /api/v1/runs (RunsEndpoints.cs:72 requires ViewOwn, not
  execute_agents) or /kobold, and a Kobold runs in and commits to A's repository. The 400 messages also reveal the
  other project's name, although GET /runs?projectId= answers 404 for it.

## Acceptance criteria

- [x] A project run on another owner's project is answered as not found, over REST and `/kobold`
- [x] Starting a run needs `execute_agents`
- [x] The refusal does not reveal the project's name
- [x] Tests: owner, non-owner, admin, a caller with `view_own` only

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-346` — leave empty until then._
