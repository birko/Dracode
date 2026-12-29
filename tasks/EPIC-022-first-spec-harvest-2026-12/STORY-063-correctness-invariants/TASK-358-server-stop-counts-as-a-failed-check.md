---
id: TASK-358
parent: STORY-063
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

- [x] A verification cut off by a stop records no result and runs again after the restart
- [x] No fix task is filed and the project's status does not change
- [x] Tests: a stop during a Critical step and during a High one

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by `VerificationGiveUpTests.A_verification_cut_off_by_the_servers_stop_leaves_nothing_and_runs_again`.

## Implementation plan

The check runner lets a stop through instead of recording a failed check, and the service then puts the project's
verification status back and leaves it awaiting verification, which the next start picks up. The whole verification runs again,
its finished steps too.

A step that ended by itself while the server was stopping is not trusted either: Ctrl+C reaches the step's process, which
then exits as if it had failed. That case is not covered by a test.
