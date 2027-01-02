---
id: TASK-415
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2027-01-02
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

# A task is told its dependencies' files by paths it cannot open

## Context

Found while fixing TASK-404, by reading the code; not reproduced by running it.

- **What happens:** a task's dependency context lists the files its dependencies created or changed, as git names them: from the repository's root. The Kobold's file tools work from its code folder (`workspace/`, or an imported project's source folder), so a file listed as `workspace/src/x.ts` is `src/x.ts` to it.
- **Where:** `DraCode.KoboldLair/Orchestrators/Drake.cs`, `BuildDependencyContextAsync` ("Files created/modified"), from `TaskRecord.OutputFiles`. The same paths go to the shared planning context (`TaskCompletionPipeline.RegisterOutputFilesWithContextAsync`): check what reads them.
- **Fix:** list them relative to the code folder, as `TaskAcceptanceService.CommittedFiles` already does for the exports check; leave out or mark a file outside it.

## Acceptance criteria

- [ ] A Kobold in a new project, in an imported one with its source in a subfolder, and in a feature worktree is given paths its tools open
- [ ] The shared planning context's paths match the paths it is asked about
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- The exports check (TASK-404)

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-415` — leave empty until then._
