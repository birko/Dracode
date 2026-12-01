---
id: TASK-237
parent: STORY-055
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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

- [x] A project with the lifecycle layer on runs the acceptance check and the checkers with
      `TaskAcceptanceEnabled` off (a test pins it, red today)
- [x] A project with the layer off behaves as before: the global setting decides
- [x] Switching the layer applies to the next finished task, without a restart

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] On a throwaway server with the default configuration, a task finished on a layer-on project is checked (a
      finding reopens it); on a layer-off project it is not

## Implementation plan

1. Drake keeps the verification settings it is given (`_verification`) and asks `Acceptance` live: the settings when
   the global `TaskAcceptanceEnabled` is on, or when the project's switch says the layer is on (defaults when no
   settings were given), else null. Only a project's switch turns it on: an unset `LifecycleEnabled` (which reads as on
   for the layer's other parts) does not, so a Drake built without a project keeps the global behaviour.
2. The three places that asked the old field (the Done gate, orphan recovery, the reopen limit) ask `Acceptance`.
3. Program.cs's comment and CLAUDE.md (the acceptance check, the lifecycle layer switch) say so.

## Notes

- Tests (`TaskAcceptanceGateTests`): a layer-on project is checked with the global setting off (red before); layer off
  or unset follows the global setting; switching the layer on applies to the next finished task. Full suite 867 passed.
- Human test (2026-12-01, throwaway server, default configuration with `TaskAcceptanceEnabled` false, live model):
  `diner-orders` (layer on) resumed through Dragon. Its next finished task went through the checkers ("ran intent,
  correctness, conventions; 1 finding(s)"), and the finding sent it back through the WrongApproach route instead of to
  Done. The off case is pinned by tests.
- The finding showed a defect elsewhere: `CONV-7` quotes a specification line ("cash or card — only these two") that
  the person's later decision removed. Wyrm's lasting records (TASK-215) are never refreshed after a specification
  changes, because Wyrm runs only for a new project.
