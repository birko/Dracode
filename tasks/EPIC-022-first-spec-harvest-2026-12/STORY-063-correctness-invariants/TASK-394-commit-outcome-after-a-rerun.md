---
id: TASK-394
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-128, SH-129]
pr: null
github-issue: null
jira-key: null
---

# A finished rerun reads as failed or uncommitted

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-128 (P2).** CommitFailed is never cleared after a later commit succeeds.
  - Where: `DraCode.KoboldLair/Orchestrators/TaskCompletionPipeline.cs:320 (success branch), set at :365,:376,:386`
  - When: A run ends with no diff (failed as transient, so retried automatically) and the retry commits: the task is Done, yet it is still reported as not committed and its worktree is kept.
  - Fix: Set task.CommitFailed = false when a commit lands (and when recovery finds nothing left to commit).
- **SH-129 (P2).** A rerun with nothing left to change is failed as 'no diff', although its fix task already did the work.
  - Where: `DraCode.KoboldLair/Orchestrators/TaskCompletionPipeline.cs:358`
  - When: A task escalated after its reopens is answered 'Handle it automatically', the fix task commits the fix, and the rerun rightly changes nothing: it fails as 'no diff', and is retried until its retries or attempts run out.
  - Needs: Lifecycle layer on, or the acceptance check on, and a task working in a feature worktree or an imported repository
  - Fix: Accept NoChanges when the task already has a CommitSha or a finished fix task, since its checks have just passed.

## Acceptance criteria

- [ ] SH-128 no longer happens
- [ ] SH-129 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-394` — leave empty until then._
