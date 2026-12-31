---
id: TASK-390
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
findings: [SH-41, SH-47]
pr: null
github-issue: null
jira-key: null
---

# A task's own files are reported as in use by others

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-41 (P2).** When a failed plan is replaced, the task's own files are flagged as being worked on by other agents.
  - Where: `DraCode.KoboldLair/Services/SharedPlanningContextService.cs:247-263; callers DraCode.KoboldLair/Models/Agents/PlanningContextGatherer.cs:63 and KoboldPromptBuilder.cs:312`
  - When: A failed task is retried and planned again, or any plan run starts whose current step modifies a file that already exists.
  - Fix: Give GetFilesInUseAsync the asking task's id and leave its own agent out; count only plans in progress.
- **SH-47 (P3).** Registered agents do not expire after 120 minutes as the comments say.
  - Where: `DraCode.KoboldLair/Services/SharedPlanningContextService.cs:98-120, 189-195; DraCode.KoboldLair/Orchestrators/TaskCompletionPipeline.cs:75, 118, 262`
  - When: A running task is cancelled or parked on a question: the files of its current step stay marked 'in use' for other tasks, and the active agent count stays too high, until a restart or until its plan moves on.
  - Fix: Unregister the agent wherever a run ends, whatever its outcome, and drop the unused cache.

## Acceptance criteria

- [x] SH-41 no longer happens
- [x] SH-47 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

1. SH-41: `GetFilesInUseAsync` takes the asking task's id, leaves out every agent of that task (its parallel batches
   included) and counts only plans in progress. The planner and the Kobold's first prompt both pass their task.
   `IsFileInUseAsync`, which nothing called, is gone.
2. SH-47: an agent is released wherever its run ends: `ExecuteTaskAsync`'s end, a parallel batch's end, and
   `UnsummonKobold` (a cancel, a reassignment, a retry, the monitor's sweep). `ReleaseAgent` counts neither a completed nor
   a failed task; Done and Failed are still recorded by the task's sync, which runs first. An agent is registered only once
   its summon succeeded.
3. The unread 120-minute cache is gone, and with it the activity timestamps nothing updated. The active count is taken from
   the agents at work, not from a number stored in `planning-context.json`.
