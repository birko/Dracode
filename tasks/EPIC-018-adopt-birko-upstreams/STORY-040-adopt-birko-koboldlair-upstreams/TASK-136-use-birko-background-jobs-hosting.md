---
id: TASK-136
parent: STORY-040
feature: null
status: done
priority: P2
assignee: ai
created: 2026-10-08
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Use Birko.BackgroundJobs hosting and registration; delete the two hosted-service bridges

## Context

`Jobs/BackgroundJobProcessorHostedService.cs` (29), `Jobs/RecurringJobSchedulerHostedService.cs` (23) and the wiring in `Program.cs` L683–708.

Framework side: Birko TASK-538 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] Registered via `AddBackgroundJobs` / `AddRecurringJob<T>`
- [x] Both bridges deleted
- [x] `FailureRecoveryJob` still runs on schedule

## Out of scope

- The framework change itself (Birko TASK-538)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

1. Red: `FailureRecoverySchedulingTests` (did not compile without `Birko.BackgroundJobs.Hosting`): the server registers
   Birko's processor and scheduler hosted services and keeps no `*HostedService` of its own in `Jobs`; the
   `failure-recovery` registration, applied to a scheduler on a test clock, enqueues nothing at 4 min 59 s and one
   `FailureRecoveryJob` at 5 min, which the host's executor runs to success.
2. `DraCode.KoboldLair.Server.csproj` imports `Birko.BackgroundJobs.Hosting` (Birko TASK-538).
3. `Program.cs`: `AddBackgroundJobs()` and `AddRecurringJob<FailureRecoveryJob>("failure-recovery", 5 min)` replace the
   hand-built queue, executor, dispatcher and the two hosted services; DraCode's own `FailureRecoveryJob` factory, added
   first, is the one used (`AddRecurringJob` only tries to add one).
4. `Jobs/BackgroundJobProcessorHostedService.cs` and `Jobs/RecurringJobSchedulerHostedService.cs` deleted.

## Notes

- **Tests:** 938 / 938 (+2). Scheduling at 10 minutes instead of 5 fails the schedule test.
- **What changes:** each run now resolves `FailureRecoveryJob` from its own DI scope (Birko's `ScopedJobExecutor`);
  DraCode's `JobExecutor` resolved from the root provider, which fails a scoped dependency under scope validation. The
  queue is in memory as before; the scheduler's clock is the registered `IDateTimeProvider` (the system clock).
- **Human test:** N/A as planned.
