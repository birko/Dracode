---
id: TASK-291
parent: STORY-059
feature: null
status: todo
priority: P0
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-18, CR-19]
pr: null
github-issue: null
jira-key: null
---

# A task file cut off mid-write reads as an area with no tasks, and the project goes on without it

## Context

- **CR-18.** `TaskTracker` saves with `File.WriteAllTextAsync` (`Models/Tasks/TaskTracker.cs`, about 393-427),
  which truncates the file in place. A kill mid-write leaves broken JSON. `LoadFromJson` (about line 560) swallows
  the parse error and returns 0 tasks; there is no fallback to the markdown list or the task store.
- **CR-19.** `DrakeExecutionService.CountTasksFromAllFiles` (about line 680) skips an area that loaded 0, so the
  project can reach AwaitingVerification with that area's work missing.

`WriteTaskFileAsync` already refuses to save an empty list over a file that holds tasks (`FileHoldsTasks`), so the
tasks are not overwritten afterwards; but a broken file does not "hold tasks" to that check either. Confirm which
way it reads.

## Acceptance criteria

- [ ] Task files are written to a temporary file and swapped in, so a kill leaves the old or the new file whole
- [ ] A task file that does not parse is an error the project shows (and the area is not counted as empty), never
      zero tasks
- [ ] A project does not leave InProgress while an area's file is unreadable
- [ ] Tests: a truncated file on load; a write interrupted before the swap

## Out of scope

- The plan files and `planning-context.json`, unless they share the same write helper

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-291` — leave empty until then._
