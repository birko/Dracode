---
id: TASK-167
parent: STORY-024
feature: null
status: done
priority: P3
assignee: agent
created: 2026-11-16
depends-on: [TASK-019]
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# Index the pending_decisions table and stop it growing without bound

## Context

Found at TASK-019's close review (2026-11-16). TASK-019 added the `pending_decisions` table
(`DraCode.KoboldLair/Data/Repositories/Sql/SqlPendingDecisionRepository.cs`). Two costs grow with it:

- **Resolved rows are never removed.** Every answered or timed-out decision stays forever, and the question and
  escalation payloads (`QuestionJson`, `EscalationJson`) have no length limit.
- **The table has no index.** Every Drake reads its project's unresolved decisions on every reload (each
  `DrakeExecutionService` cycle, 30s), and every Drake's timeout sweep (`DrakeMonitoringService`, 60s) reads the
  expired decisions of all projects. Both are full scans.

Harmless at today's volume (nothing parks a task in production before TASK-020), so this is housekeeping, not a
defect.

**Grilled 2026-12-08.**

- **Retention.** Resolved decisions are kept for their project's life and go with it. They are not dead history: a
  Kobold hears its task's past answers on every run (TASK-022), dependent tasks inherit them (TASK-175), and agent
  answers wait for review (TASK-208). Deleting a project used to leave them behind.
- **Size.** A decision over 256 KB in all (question, escalation and proposal JSON) is refused, never truncated
  mid-JSON. The caller falls back as when there is no decision store.
- **Indexes.** The four lookups, through Birko's `IIndexingStoreFactory`.

## Acceptance criteria

- [x] Queries on unresolved decisions by project, by task, and by timeout use an index (check how Birko.Data.SQL declares one; if it cannot, say so here and choose the nearest option)
- [x] Resolved decisions older than a retention period (configurable, with a default) are removed, or the reason to keep them is written down (kept for the project's life, above; removed with the project)
- [x] Payloads over a stated size are refused or truncated when a decision is created (refused over 256 KB)
- [x] Tests cover the retention sweep and the size limit

## Out of scope

- The parking and timeout behaviour itself (TASK-019)

## Human test plan

N/A — storage housekeeping, fully asserted by repository-level tests.

## Implementation plan

1. `StoreRepository.EnsureIndexesAsync` (on Birko's `IIndexingStoreFactory`, SQL and MongoDB, on an existing table too).
   `SqlPendingDecisionRepository.InitializeAsync` ensures four indexes:
   - `DecisionId`;
   - `TaskId`;
   - `(ProjectId, ResolutionKind)`;
   - `TimeoutAt` where `ResolutionKind IS NULL`.

   A failure is logged, not fatal.
2. `CreateAsync` refuses a decision over `MaxPayloadBytes` (256 KB of UTF-8 across the three payloads) with
   `DecisionTooLargeException`. `Drake.ParkTaskAsync` catches it and returns false (the no-store path). TASK-255's
   another-proposal treats it as no new proposal.
3. `DeleteForProjectAsync(projectId)`, called by `ProjectService.DeleteProjectAsync` (`Decisions`, set in `Program.cs`).
   The reply names how many were removed.

## Notes

- 2026-12-08:
  - `PendingDecisionHousekeepingTests` (6);
  - `ProjectDeletionTests` +1;
  - `EscalationToHumanTests` +1;
  - full suite 1265/1265 (Release);
  - 7 mutations, all killed: one survived at first (the escalation not counted toward the limit) until a test for it
    was added.
