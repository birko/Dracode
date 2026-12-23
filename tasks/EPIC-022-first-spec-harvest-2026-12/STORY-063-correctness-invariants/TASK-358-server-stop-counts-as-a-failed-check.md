---
id: TASK-358
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-178]
pr: null
github-issue: null
jira-key: null
---

# Stopping the server during a project verification is recorded as a failed check

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-178.** `DraCode.KoboldLair.Server/Services/VerificationCheckRunner.cs:47`. ProcessRunner throws
  OperationCanceledException when the stopping token is cancelled; the broad catch turns it into ExitCode -1 and
  Passed=false. The loop in WyvernVerificationService (line 112) then fails every later step the same way. With a
  Critical step, VerificationFixTasks.AddAsync (no token) files 'Fix build failure: ... Error: Error executing check:
  ...canceled' and the project goes to InProgress. With only High steps (e.g. pytest) the run counts as Passed and the
  project becomes Completed without being verified.

## Acceptance criteria

- [ ] A verification cut off by a stop records no result and runs again after the restart
- [ ] No fix task is filed and the project's status does not change
- [ ] Tests: a stop during a Critical step and during a High one

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-358` — leave empty until then._
