---
id: TASK-342
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P0
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-48, SH-194]
pr: 273
github-issue: null
jira-key: null
---

# Resetting an imported project deletes files in the person's own repository

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-48.** `DraCode.KoboldLair/Services/ProjectService.cs:1136`. ResetProjectAsync takes its folder from
  ResolveProjectFolder, which returns Metadata SourcePath for an imported project. It then deletes tasks/, workspace/,
  .worktrees/, analysis.md, analysis.json and others there. An imported repo with its own tasks/ or workspace/ folder
  loses it. KoboldLair's generated files under Paths.Output (projects path) are not deleted.
- **SH-194.** `DraCode.KoboldLair/Services/ProjectService.cs:1158`. ResetProjectAsync takes projectFolder from
  ResolveProjectFolder, which returns Metadata.SourcePath for an imported project whose folder exists. TryDelete then
  recursively deletes <SourcePath>/tasks, /workspace, /kobold-plans and /.worktrees, plus analysis.md, analysis.json
  and notifications.json there, while KoboldLair's own files in Paths.Output are left in place.

Until it is fixed, do not reset an imported project.

## Acceptance criteria

- [x] Resetting an imported project changes nothing under its source folder
- [x] The reset clears KoboldLair's own generated files under the project's `Paths.Output`, for imported and created
      projects alike
- [x] Tests: an imported project whose repository has its own `tasks/`, `workspace/` and `analysis.md`; a created
      project

## Out of scope

- SH-53, SH-54 and SH-55 (what a reset leaves behind or removes unannounced) are in the same method and unverified: [[TASK-359]]

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-342` — leave empty until then._
