---
id: TASK-352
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
findings: [SH-171, SH-172]
pr: null
github-issue: null
jira-key: null
---

# An automatic retry clears its own wait and loses the previous error

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-171.** `DraCode.KoboldLair.Server/Jobs/FailureRecoveryJob.cs:277`. RetryTaskAsync sets task.NextRetryAt, then
  line 280 calls drake.UpdateTask(task, Unassigned). For Unassigned, that calls TaskTracker.ClearError
  (Drake.cs:2465-2468), which sets NextRetryAt to null (TaskTracker.cs:223). On the next failure RetryCount > 0, so
  SetError (TaskTracker.cs:204-207) sets a time only when the provider sent Retry-After. A task failing repeatedly
  with a network error is therefore retried on every 5-minute cycle, and its 5 retries are used up in about 25 minutes
  of cycles. Even without the clear, the delay is counted from the retry's start, and the 30-minute step, set by the
  5th retry, would never be waited.
- **SH-172.** `DraCode.KoboldLair.Server/Jobs/FailureRecoveryJob.cs:283`. Line 280 (drake.UpdateTask to Unassigned)
  has already set task.ErrorMessage to null through ClearError. Line 283 then builds "Retry 1/5 - Previous error:
  {task.ErrorMessage}" from that null. The saved task, and view_task_details, show "Retry 1/5 - Previous error: " with
  nothing after it.

## Acceptance criteria

- [x] After a retry fails, the next one waits the configured backoff, or Retry-After when that is later
- [x] The retried task's message carries the previous error
- [x] Tests: two failures in a row, and the message

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by `BlockedAreaDrakeTests` (the recovery job through a Drake, five failures in a row) and `ClassifiedFailureTests`.

## Implementation plan

The wait is set when the failure is recorded (`TaskTracker.SetError`), from the retries made so far, so all five steps are
used and nothing done as the retry starts can lose it. `TaskTracker.StartRetry` makes the retry's changes in one step, the
task store's copy included.
