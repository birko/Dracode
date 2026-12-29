---
id: TASK-376
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-227]
pr: null
github-issue: null
jira-key: null
---

# A project folder inside another git repository gets no repository of its own

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-227 (P1).** Project folders inside another git checkout get no repository of their own.
  - Where: `DraCode.KoboldLair/Services/ProjectGit.cs:32; Birko.VersionControl.Git/GitService.cs:68-80`
  - When: Running the server from a source checkout with the shipped settings (dotnet run or the AppHost) and approving a project.
  - Fix: Create a repository unless 'git rev-parse --show-toplevel' is the project folder itself.

## Acceptance criteria

- [ ] SH-227 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-376` — leave empty until then._
