---
id: TASK-210
parent: STORY-052
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-25
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: [TASK-212]
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Task states use the lifecycle vocabulary

## Context

FEATURE-078 D1. Task states become to do · in progress · verify · done · cancelled, with "blocked" as a flag on a
task rather than a state. Task states are stored as numbers, so new members are appended, never renumbered.

Decisions: FEATURE-078 D1.

## Acceptance criteria

- [x] Tasks can be in verify and cancelled; blocked is a flag a task carries in any state
- [x] Stored task states keep their numbers; existing data reads the same
- [x] The web UI, Dragon and the task files show the new vocabulary

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] The Board shows a task in verify and a blocked task

## Implementation plan

Decided with the owner 2026-11-28:
- **Model:** append `Verify` (7) and `Cancelled` (8); blocked is a flag with its reason; old values read as before.
- **Failed:** kept as a state of its own beside the five.
- **Verify / blocked:** a task waiting on a review or approval card is in verify; one waiting on an answer is in
  progress, flagged blocked; one behind a failed or cancelled dependency is flagged blocked.
- **Cancel:** from Dragon (Warden), REST and the Board (the owner added the Board).

Blocked is derived (`TaskLifecycle.BlockedReason`) from what the task already records (a failed dependency, a question,
a cancelled dependency), not a second stored field that could disagree with it.

Steps:
1. Red: `TaskLifecycleTests` (numbers, vocabulary and flags, a cancelled dependency, the task file read back from
   Markdown alone, picking, cancelling), the review-park assertions changed to `Verify` (gate and checker tests), a REST
   test, Warden's cancel tool, and the Board specs (five columns, the flag, Cancel in two steps, a refusal).
2. `TaskStatus.Verify` / `Cancelled`; `Models/Tasks/TaskLifecycle.cs` (state, blocked reason, parked, parked status,
   cancel outcome).
3. Drake: every parked check through `IsParked`; parking a review in `Verify`; reconciling to the decision's kind;
   `CancelTaskAsync`. `DrakeFactory.CancelTaskAsync` (Drake, task file, store). Cancelled counts as finished for an
   area and the project.
4. Task file: the lifecycle word, the blocked flag, then the stored word; lifecycle counts in the summary.
5. Dragon: Warden's `cancel_task`; `view_task_details`, `project_progress` and `batch_task_operations` in the new
   vocabulary.
6. REST: `state` and `blocked` on task views; `POST /tasks/{id}/cancel`.
7. Web: the Board's five columns, the blocked flag, Cancel / Cancel it / Keep; Verify and Cancelled in the homepage
   chart and the Stats tab.
8. CLAUDE.md.

## Notes

- 2026-11-28: done. .NET suite 821 passed; web e2e 197 passed (the board specs' column expectations updated for five
  columns; a summary test now reads the lifecycle counts).
- Human test: a throwaway server (Testing, scratch database) behind the client host, a project with eight tasks seeded
  in every state, viewed in Chrome. The Board showed To do 3 (one flagged "waits on cancelled task api-4", one
  "blocked by a failed task"), In progress 1 ("waiting on your answer"), Verify 1, Done 1, Failed · Cancelled 2. Cancel →
  "Cancel it" moved api-5 to Failed · Cancelled, and the server's task list read it Cancelled. Fixed from looking at
  it: the long blocked flag overflowed its card (b-badge does not wrap; now a wrapping span in b-badge's warning
  colours), and the Board's reason read "Cancelled: Cancelled on the board" (now "from the board").
