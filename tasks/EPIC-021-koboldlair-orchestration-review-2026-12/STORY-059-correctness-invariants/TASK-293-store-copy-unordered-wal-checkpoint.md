---
id: TASK-293
parent: STORY-059
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-23, CR-24]
pr: null
github-issue: null
jira-key: null
---

# The task store's copy can land out of order, and a WAL checkpoint can drop an entry

## Context

Two low-impact gaps in how task state is persisted.

- **CR-23.** `TaskTracker.SyncToRepository` (`Models/Tasks/TaskTracker.cs`, about line 807) starts a `Task.Run`
  per change and swallows errors. Two quick updates can reach the store in the wrong order, so the REST views show
  an older status until the next change. The tracker and the file stay right (TASK-153: the store is a copy).
- **CR-24.** The WAL checkpoint (`Drake.cs:4207-4208`) deletes the log after a save; an entry appended between the
  save's snapshot and the delete is lost.

## Acceptance criteria

- [ ] Changes to one task reach the store in the order they were made; a failed write is logged with the task id
- [ ] A checkpoint keeps any entry appended after the snapshot it saved
- [ ] A test for each

## Out of scope

- Making the store the source of truth for task state

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-293` — leave empty until then._
