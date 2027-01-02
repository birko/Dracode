---
id: TASK-402
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-3, SH-4, SH-79]
pr: null
github-issue: null
jira-key: null
---

# Parallel plan execution: skipped steps and kept worktrees

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-3 (P3).** Parallel execution mode skips step batches that hit the Kobold limit and starts the next group anyway.
  - Where: `DraCode.KoboldLair/Orchestrators/Drake.cs:1692`
  - When: A parallel plan whose group has more batches than the project's free Kobold places (default limit 1, MaxParallelSteps 3).
  - Needs: Planning:ExecutionMode = parallel
  - Fix: Run refused batches again when a place frees (cap batches at the limit), and never start the next group while a step of this one is Pending.
- **SH-4 (P3).** Parallel execution mode never releases the feature worktree it acquired.
  - Where: `DraCode.KoboldLair/Orchestrators/Drake.cs:1542`
  - When: Any task on a feature branch run in parallel mode; its worktree stays until the Drake is gone.
  - Needs: Planning:ExecutionMode = parallel
  - Fix: Release the worktree on the parallel return too (one release for every exit).
- **SH-79 (P3).** A parallel batch's step tracking starts on a sibling's step, so its reflect reminder and auto-completion are about the wrong step.
  - Where: `DraCode.KoboldLair/Models/Agents/Kobold.cs:1183`
  - When: Parallel execution with a batch whose assigned steps do not include the plan's first open step.
  - Needs: KoboldLair:Planning:ExecutionMode = parallel (default multi-step)
  - Fix: In batch mode choose and advance the current step among BatchSteps only.

## Acceptance criteria

- [x] SH-3 no longer happens
- [x] SH-4 no longer happens
- [x] SH-79 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

1. SH-3: a batch already waited for a free place (TASK-378). Left was a batch that ended with its steps open (out of turns, a model that stopped): the next group started on them anyway. Now no group starts while a step of the one before is open; the run ends and the task is taken up again from its plan.
2. SH-4: already fixed by TASK-395 (one release for every exit, tested with a parallel plan in `ImportedProjectPipelineTests`).
3. SH-79: a batch starts on its own first open step, moves among its own steps, stops once they are done, and `update_plan_step` refuses a step of another batch.
