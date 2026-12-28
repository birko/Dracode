---
id: TASK-355
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-49, SH-71, SH-221, SH-2, SH-46, SH-83, SH-125, SH-226]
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

- [x] An imported project is analysed and executed without a server restart
- [x] Its feature branches are created in the source repository, where its worktrees and merges look (none for a project
      that refers to code outside its repository, below)
- [x] Tests: import then analysis in one server run; a feature branch and its worktree in the source repository

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by `ImportedProjectPipelineTests`: import, specification, analysis and execution in one run, on a real git
repository with a scripted model.

## Implementation plan

The two causes: the agents are enabled at import as at creation, and Wyvern makes branches in the imported source. Once
branches were right, imported tasks reached worktrees for the first time, and these had to be right too:

- **The folder in the worktree.** The Kobold was sent to `<worktree>/workspace`, an empty folder for an imported project; it
  now works in the source's folder there, also when the source is a subfolder of its repository.
- **References outside the repository.** `../../Shared` does not resolve from `.worktrees/<branch>`, so nothing would build.
  Such a project gets no feature branches and works in its source folder, as it did before.
- **Parallel batches** (SH-2, SH-83) worked in the main folder while the worktree was committed; they get its folder.
- **Orphan recovery's checks** (SH-125) read the main folder; they read the worktree.
- **`.worktrees/`** (SH-226) could be committed by a task without a feature; it now ignores itself. File lists and module
  APIs leave it out (SH-46).

A feature given its branch before this fix has it only in KoboldLair's folder. It is left so: its tasks go on in the source
folder, where their earlier work is.

Found on the way: TASK-372, the Git tab and merges assume the base branch is `main`.
