---
id: TASK-388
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
findings: [SH-76, SH-43]
pr: null
github-issue: null
jira-key: null
---

# The server's stop waits on an analysis, and drops queued plan saves

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-76 (P2).** Stopping the server cannot cancel a running pre-analysis or analysis.
  - Where: `DraCode.KoboldLair/Agents/WyrmPreAnalysisAgent.cs:144`
  - When: The server is stopped while an analysis or pre-analysis has a model call longer than 30 s, with Kobolds running in another project.
  - Fix: Pass the stopping token through RecommendAsync/AnalyzeSpecificationAsync and through ProjectService and Wyvern's analysis, without marking the project Failed when it is cancelled.
- **SH-43 (P3).** Disposing the plan service discards queued plan saves, although its comment says they are flushed.
  - Where: `DraCode.KoboldLair/Services/KoboldPlanService.cs Dispose and PlanSaveQueue.Dispose`
  - When: The server stops within 2.5 s of a recovery retry that cleared a plan's escalation history; the old history is back after the restart.
  - Fix: Add a FlushAllAsync to KoboldPlanService and call it from ShutdownFlushService.

## Acceptance criteria

- [x] SH-76 no longer happens
- [x] SH-43 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

- SH-76: the service's stopping token reaches every model call of a pre-analysis and an analysis (whole, repaired or in parts).
  A cancelled one changes nothing: the project keeps its status and is analysed after the restart. Once the breakdown is
  read it is finished and saved, since its features are marked planned by then.
- SH-43: `KoboldPlanService.FlushAllAsync` writes every plan still in its debounce; `ShutdownFlushService` calls it after the
  Drakes' saves.
