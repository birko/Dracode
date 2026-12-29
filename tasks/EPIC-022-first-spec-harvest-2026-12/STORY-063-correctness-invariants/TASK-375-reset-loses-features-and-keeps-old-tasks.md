---
id: TASK-375
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-55, SH-53]
pr: null
github-issue: null
jira-key: null
---

# A project reset loses the features and leaves the old tasks

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-55 (P1).** Reset deletes the project's features while saying only analysis, tasks, plans and workspace are cleared.
  - Where: `DraCode.KoboldLair/Services/ProjectService.cs ResetProjectAsync (TryDelete specification.features.json); DraCode.KoboldLair/Agents/Tools/ResetProjectTool.cs`
  - When: A person with recorded features and decisions confirms reset_project to run the project again.
  - Fix: Keep the features file on a reset, putting the features back to Ready with their task ids and branches cleared; or at least name the loss in the confirmation.
- **SH-53 (P2).** Reset leaves the project's task rows (and plan rows and decisions) in the database.
  - Where: `DraCode.KoboldLair/Services/ProjectService.cs:1172 ResetProjectAsync`
  - When: Reset a project that has done or failed tasks: the board shows old and new tasks together, and old failed tasks stay in Needs you.
  - Fix: Delete the project's task rows, plan rows and decisions in ResetProjectAsync, with the code DeleteProjectAsync uses.

## Acceptance criteria

- [x] SH-55 no longer happens
- [x] SH-53 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

- The features file stays: features begun or built go back to Ready without tasks and branch, ledgers untouched. One that
  does not parse refuses the reset, nothing changed.
- Task and plan rows go, with the code a deletion uses, and the decisions of tasks. Answers about the whole project stay
  for the next analysis.
- A kept feature keeps its id, so `CreateFeatureBranchAsync` would have reused the old build's branch: a feature without a
  branch now gets an unused name (`-2`). Old branches are never deleted.
