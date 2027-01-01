---
id: TASK-398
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
findings: [SH-35, SH-173, SH-34, SH-37, SH-175]
pr: null
github-issue: null
jira-key: null
---

# Dragon's task tools: missing areas, short ids, ignored arguments

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-35 (P2).** Progress and task lists leave out areas whose supervisor is unloaded.
  - Where: `DraCode.KoboldLair/Agents/Tools/ProjectProgressTool.cs:302 (GetTasksForProject); DraCode.KoboldLair/Agents/Tools/ViewTaskDetailsTool.cs GetTasksForProject`
  - When: A project with a finished backend area and a running frontend area: Dragon reports 0/10 instead of 10/20, and a backend task is 'not found' in the detail action.
  - Fix: Take each area from its live Drake, else from its task file, area by area, in one helper shared by both tools.
- **SH-173 (P2).** retry_failed_task list shows ids that its retry action does not accept.
  - Where: `DraCode.KoboldLair/Agents/Tools/RetryFailedTaskTool.cs:170`
  - When: A person asks Dragon to list failed tasks and retry one of them.
  - Fix: Resolve a task reference by prefix (as CancelTaskTool does) in retry_failed_task and set_task_priority, or print full ids.
- **SH-34 (P3).** show_areas in view_task_details list has no effect for a boolean true.
  - Where: `DraCode.KoboldLair/Agents/Tools/ViewTaskDetailsTool.cs:169`
  - When: Warden calls view_task_details list with show_areas: true, as the schema says; the By Area section is missing.
  - Fix: Read the boolean from bool, JsonElement or string case-insensitively (as ResetProjectTool does for keep_history).
- **SH-37 (P3).** modify_plan never works when a model calls it: it requires 'operation' and 'reason' to be .NET strings, but tool arguments arrive as JsonElement values.
  - Where: `DraCode.KoboldLair/Agents/Tools/ModifyPlanTool.cs ExecuteAsync ('operationObj is not string', 'reasonObj is not string')`
  - When: A Kobold calls modify_plan with valid arguments.
  - Needs: KoboldLair:Planning:AllowPlanModifications=true (and AutoApproveModifications=true for a change to be applied)
  - Fix: Read operation and reason with ToString() / JsonElement.GetString(), as UpdatePlanStepTool does.
- **SH-175 (P3).** retry_all with no live Drake does not update the task store, so the REST views still show the tasks as Failed.
  - Where: `DraCode.KoboldLair/Agents/Tools/RetryFailedTaskTool.cs:273`
  - When: retry_all on a paused project after a server restart (no Drake loaded); on a running project it lasts only until the task is picked up.
  - Fix: Have retry_all call DrakeFactory.RetryFailedTaskAsync for each failed task.

## Acceptance criteria

- [x] SH-35 no longer happens
- [x] SH-173 no longer happens
- [x] SH-34 no longer happens
- [x] SH-37 no longer happens
- [x] SH-175 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

1. **SH-35.** `ProjectTasks.Areas` gives every area, from its live Drake or else its task file. `project_progress`,
   `view_task_details`, `retry_failed_task`, `cancel_task` and `batch_task_operations` (same gap: a fully blocked area has no
   Drake) use it. An unreadable file is named in the reply and hides no other area.
2. **SH-173.** `ProjectTasks.Find` takes the id, its first 8 characters or the tag; a reference to several tasks changes nothing.
3. **SH-34.** `ToolArguments.ReadFlag`; the breakdown is by the project's areas.
4. **SH-37.** `ToolArguments.ReadText`. With the tool reachable, the plan also stays on the step being worked when steps move,
   finished steps are refused, and a parallel batch changes only its own.
5. **SH-175.** `retry_all` retries each task through `DrakeFactory.RetryFailedTaskAsync`; `reset_blocked` likewise.

Not changed: reassigning a task no Drake holds still updates its file only, not its store row.

Tests: `CouncilTaskToolsTests`, `ModifyPlanToolTests`, `PlanRunProgressTests`.
