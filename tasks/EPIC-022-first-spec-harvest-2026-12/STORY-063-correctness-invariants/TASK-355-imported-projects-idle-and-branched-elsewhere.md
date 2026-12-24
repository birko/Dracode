---
id: TASK-355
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
findings: [SH-49, SH-71, SH-221]
pr: null
github-issue: null
jira-key: null
---

# An imported project stays idle until a restart, and its feature branches go to the wrong repository

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-49.** `DraCode.KoboldLair/Services/ProjectService.cs:1457`. RegisterExistingProject never enables
  project.Agents (AgentConfig.Enabled defaults to false), while RegisterProject does at line 229 for exactly this
  reason. Import, write a spec and approve while the server runs: Wyrm runs (it checks no flag), then
  WyvernProcessingService skips the project as 'Wyvern disabled' until InitializeProjectConfigurationsAsync runs at
  the next start.
- **SH-71.** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:306`. CreateFeatureBranchAsync creates the branch in
  _outputPath, the KoboldLair folder (git-initialised by CreateProjectFolderAsync). WorktreeManager.GetProjectFolder
  uses the imported SourcePath, and 'git worktree add <path> <branch>' there fails because the branch does not exist.
  SetupFeatureBranchWorktreeAsync logs 'Failed to create worktree' and the task gets no isolated feature worktree.
- **SH-221.** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:306`. ProjectService.CreateWyvernFor passes
  project.Paths.Output as Wyvern's _outputPath, and CreateFeatureBranchAsync creates the branch there. For
  IsExistingProject, WorktreeManager.GetProjectFolder returns SourcePath, so `git worktree add` at
  WorktreeManager.cs:101 names a branch that repository lacks and returns null. The task then runs in, and commits to,
  whatever branch the imported source has checked out, and the Git tab lists no feature branch.

Two causes on one path: agents left disabled at import, and Wyvern using KoboldLair's folder as the repository.

## Acceptance criteria

- [ ] An imported project is analysed and executed without a server restart
- [ ] Its feature branches are created in the source repository, where its worktrees and merges look
- [ ] Tests: import then analysis in one server run; a feature branch and its worktree in the source repository

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-355` — leave empty until then._
