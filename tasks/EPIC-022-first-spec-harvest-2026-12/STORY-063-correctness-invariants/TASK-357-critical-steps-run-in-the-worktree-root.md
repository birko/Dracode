---
id: TASK-357
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-126]
pr: null
github-issue: null
jira-key: null
---

# A feature task's build checks run in the worktree root instead of the code folder

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-126.** `DraCode.KoboldLair/Orchestrators/TaskCompletionPipeline.cs:271`. workspacePath = worktreePath ?? the
  Kobold's working directory. ExecuteTaskAsync points the Kobold at <worktree>/workspace, but the step starts in
  <worktree>. `dotnet build` there finds no project and exits 1, so good work is reopened; `npx tsc --noEmit` finds no
  tsconfig.json in the root and is silently skipped. A task with no feature runs its steps in workspace/ as
  documented.

## Acceptance criteria

- [ ] Critical steps after a feature task run in the folder its Kobold worked in
- [ ] A task without a feature, and an imported project, keep the folder they use now
- [ ] Tests: a step that passes only in the code folder

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-357` — leave empty until then._
