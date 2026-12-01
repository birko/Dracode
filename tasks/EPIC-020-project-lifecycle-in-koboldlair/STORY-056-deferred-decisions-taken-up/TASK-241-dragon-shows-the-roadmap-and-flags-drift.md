---
id: TASK-241
parent: STORY-056
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-01
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Dragon's progress view shows the roadmap across features and tasks, and flags drift

## Context

FEATURE-078 D13, approved by the owner on 2026-12-01 (deferred until the rendered plan, D2, shipped). A project's
features (with their decision ledgers, D6) and its tasks (with their lifecycle states, D1) are shown together, so a
person sees the plan and the work side by side, and where they have drifted apart.

## Acceptance criteria

- [ ] Dragon's progress (Warden's `project_progress`, or its own action) lists each feature with its tasks and their
      states, plus "Other work" for tasks with no feature
- [ ] It flags drift, each with what to do:
      - a feature with approved or changed decisions but no tasks;
      - a task linked to no feature;
      - a feature marked done with open tasks;
      - a removed or deferred decision whose tasks are still open
- [ ] The web workspace shows the same (a view or a section of an existing tab)

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [ ] On a throwaway server, a project with one feature fully tasked and one with an approved decision but no task:
      the view lists both, and flags the second

## Implementation plan

_Populated by `/tasks plan TASK-241` — leave empty until then._
