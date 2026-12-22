---
id: TASK-335
parent: STORY-061
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [CR-43]
pr: null
github-issue: null
jira-key: null
---

# Kobold specification watch: the version and hash check in a class of its own

## Context

Filed by TASK-311, which split `Kobold.cs` along the first two of the seams the review named (CR-43): the prompt text
went to `KoboldPromptBuilder`, `RunOutcomePolicy` already stood alone (TASK-282), and the basic plan path was deleted.
`Kobold.cs` is 1,979 lines after it. This is one of the seams left.

`Kobold.EnsureCurrentSpecificationAsync` (TASK-297) and `SpecificationChangeNote` (TASK-320) check whether the
specification changed since the task was assigned and replace only its text in the context. They sit in `Kobold`
beside the run paths, reading `_assignedSpecificationText`, the version and the path.

## Acceptance criteria

- [ ] A `SpecificationWatch` class owns the version and hash check, the text replacement and the change note, with
      its own tests; every run path calls it as before
- [ ] No behaviour change: the existing suite passes

## Out of scope

- The other seams of CR-43 (each its own task)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked at the user's request (2026-12-22, TASK-333–335 now), last of the three
