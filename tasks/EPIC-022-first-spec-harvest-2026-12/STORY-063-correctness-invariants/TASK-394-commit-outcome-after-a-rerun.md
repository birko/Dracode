---
id: TASK-394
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
- **Added while fixing TASK-393 (P2).** A task cancelled while its finished run is still being checked is marked done, or reopened, when the checks end.
  - Where: `DraCode.KoboldLair/Orchestrators/TaskCompletionPipeline.cs:SyncTaskFromKoboldCoreAsync`, `AcceptanceGate.cs:PassesAcceptanceAsync`
  - Fix: Ask again after the checks whether the task was taken from the run, and write nothing over it if so.

## Acceptance criteria

- [x] SH-128 no longer happens
- [x] SH-129 no longer happens
- [x] A task cancelled while its finished work is checked stays cancelled
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

1. **SH-128.** `CommitFailed` is cleared when a commit lands, when a run finds its work already committed, and when a crash
   replay finds the landed commit (which now also replaces an older attempt's).
2. **SH-129.** A run with no changes is accepted when the task has a commit of its own or a finished fix task.
3. **The cancel.** `TaskCompletionPipeline.WasTaken` is asked again after the verification steps, the checks and the plan's
   revision, and a run's last write goes through `UnlessTakenAsync`, which a cancel cannot interleave with. The same holds for
   a task refined or given to another agent type meanwhile, and for one finished by recovery.

Tests: `CompletionPathTests`, `TaskCompletionPipelineTests`.
