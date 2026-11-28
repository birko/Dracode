---
id: TASK-212
parent: STORY-052
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-25
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-210, TASK-211]
blocks: [TASK-213]
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# The plan is rendered in the standard lifecycle layout, read-only

## Context

FEATURE-078 D2, D3, D31. Each project's plan is written out as the standard layout — the project as an epic, each
feature as a story, each unit of work as a task with acceptance criteria, dependencies, priority and a human test plan.
The database stays the source of truth; the files are a one-way, read-only rendering. The current per-area task lists
are kept alongside until this ships.

Decisions: FEATURE-078 D2, D3, D31.

## Acceptance criteria

- [x] A switched-on project's plan is rendered as epic, stories and tasks in the standard layout
- [x] The rendering follows every change and is never read back
- [x] The per-area task lists keep working beside it

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] Open a switched-on project's folder: its plan reads as epic, stories and tasks matching the Board

## Implementation plan

Decided with the owner 2026-11-28 (all recommended answers):
- **Where:** the project's `tasks/` folder, beside the per-area lists (they are files, the plan is folders).
- **Stories:** one per specification feature; tasks with none in "Other work".
- **Numbers:** fixed TASK-NNN the first time, kept in an id file; the tag and KoboldLair id shown inside.
- **Human test plan:** rendered as "Not written yet"; writing them belongs to the analysis.

Steps:
1. Red: `ProjectPlanRendererTests` (the layout and what each file carries; numbers and names fixed across renders and
   new work numbered next; a hand-edited file removed, nothing outside the rendered folders touched) and a factory test
   (rendered on a save when on, not when off, at once when switched on, and after a cancel with no Drake).
2. `Services/ProjectPlanRenderer.cs`.
3. `Drake.OnTasksSaved`, called after each task-file save (its failure logged); `DrakeFactory.RenderPlanAsync` (from
   the area files and the specification's features, one rendering of a project at a time) and the same after the
   changes it makes without a Drake; `ProjectService.SetLifecycleEnabledAsync` renders when switched on.
4. CLAUDE.md (the rendered plan, the folder layout).

## Notes

- 2026-11-28: done. Full suite 825 passed (no client change). The render after a change made without a Drake was
  written before its test assertion (found in the human test), so that one was not red first.
- Human test: a throwaway server; a project created with the layer off, seeded as Wyvern and Drake leave it (two
  features in the sidecar, backend and frontend task files, the same tasks in the store). Switching the layer on through
  `PATCH /lifecycle` rendered EPIC-001-cafe212 with STORY-001 Ordering (TASK-001 done, 002 verify, 005 to do),
  STORY-002 Menu display (003 failed, 004 to do · blocked by a failed task) and STORY-003 Other work (006), each task
  with its dependencies as TASK numbers and its acceptance criteria. Cancelling doc-1 through the API (no Drake held it)
  re-rendered TASK-006 as cancelled with its note. The Board in Chrome showed the same states.
- Found by the human test and fixed: changes DrakeFactory makes in a task file with no Drake (retry, cancel, priority,
  an overturned answer) did not re-render the plan.
