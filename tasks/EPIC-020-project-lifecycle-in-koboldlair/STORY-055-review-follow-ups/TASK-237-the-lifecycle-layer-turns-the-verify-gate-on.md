---
id: TASK-237
parent: STORY-055
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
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

# The lifecycle layer turns the verify gate on for its project

## Context

Found at FEATURE-078's review (2026-12-01, D8). The checker agents run inside the acceptance check
(`TaskAcceptanceService`), which exists only when the global `KoboldLair:Verification:TaskAcceptanceEnabled` is on
(Drake.cs:143), and that is `false` by default (appsettings.json). So a project with the lifecycle layer switched on
(D5) gets no checker, no reopen and no escalation with the default configuration; `LifecycleOn` is only read inside the
already-off path.

Decided by the person: a project with the layer on always gets the acceptance check and its checker agents, whatever
the global setting; the global setting keeps governing projects with the layer off.

## Acceptance criteria

- [ ] A project with the lifecycle layer on runs the acceptance check and the checkers with
      `TaskAcceptanceEnabled` off (a test pins it, red today)
- [ ] A project with the layer off behaves as before: the global setting decides
- [ ] Switching the layer applies to the next finished task, without a restart

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [ ] On a throwaway server with the default configuration, a task finished on a layer-on project is checked (a
      finding reopens it); on a layer-off project it is not

## Implementation plan

_Populated by `/tasks plan TASK-237` — leave empty until then._
