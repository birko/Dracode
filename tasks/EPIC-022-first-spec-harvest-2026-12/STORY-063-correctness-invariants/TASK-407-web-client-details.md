---
id: TASK-407
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-13, SH-14, SH-16, SH-17]
pr: null
github-issue: null
jira-key: null
---

# Web client: layouts, unreachable server and live runs

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-13 (P3).** Loading a saved layout that has no Dragon width keeps the current dragged width.
  - Where: `DraCode.KoboldLair.Client/src/views/project-workspace.ts:341`
  - When: Save a layout at Dragon's default width, drag the divider, load the layout.
  - Fix: On loading a layout, remove the workspace's split when the layout has none (a replace, not a merge).
- **SH-14 (P3).** Average task time can read '1 min 60 s' or '60 s'.
  - Where: `DraCode.KoboldLair.Client/src/views/stats-tab.ts:43`
  - When: An average task time within half a second below a full minute.
  - Fix: Round the whole number of seconds first.
- **SH-16 (P3).** An unreachable server is reported as 'The server answered 0.'.
  - Where: `DraCode.KoboldLair.Client/src/views/home-view.ts:259`
  - When: The server is stopped or unreachable when a screen loads.
  - Fix: One helper that words a failed response, saying the server cannot be reached for status 0, used by every view.
- **SH-17 (P3).** One failed reload after a stream reconnect replaces a live run view for good.
  - Where: `DraCode.KoboldLair.Client/src/views/run-view.ts:130`
  - When: The live run's stream drops and reconnects, and the one status request after it fails.
  - Fix: Clear _error on a successful load, and keep the shown run when a reload fails.

## Acceptance criteria

- [ ] SH-13 no longer happens
- [ ] SH-14 no longer happens
- [ ] SH-16 no longer happens
- [ ] SH-17 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-407` — leave empty until then._
