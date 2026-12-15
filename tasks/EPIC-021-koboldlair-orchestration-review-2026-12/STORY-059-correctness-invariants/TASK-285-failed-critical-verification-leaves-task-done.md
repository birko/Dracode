---
id: TASK-285
parent: STORY-059
feature: null
status: todo
priority: P0
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-7]
pr: null
github-issue: null
jira-key: null
---

# A failed Critical post-task verification step leaves the task Done

## Context

`Drake.cs:1478-1492`: when a task goes to Done, `RunPostTaskVerificationAsync` runs Wyrm's Critical verification
steps (a build, `tsc --noEmit`). When it returns false the code logs "task remains Done but verification errors
were logged" and goes on to the handoff note and the commit. So a task that broke the build is Done and committed,
and tasks that depend on it start on a broken workspace.

A step naming a file not written yet is already skipped as not applicable (TASK-277), so a failure here is a real
one.

## Acceptance criteria

- [ ] A failed Critical step reopens the task with the step's output as the finding, through the same route and
      attempt count as an unmet acceptance promise
- [ ] This holds whether or not the acceptance check is enabled for the project
- [ ] A step skipped as not yet applicable still does not fail the task
- [ ] Regression test: a task whose Critical step exits non-zero is not Done

## Out of scope

- Project-level verification after all tasks (`WyvernVerificationService`, TASK-263)
- The cap on reopen rounds (TASK-288)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-285` — leave empty until then._
