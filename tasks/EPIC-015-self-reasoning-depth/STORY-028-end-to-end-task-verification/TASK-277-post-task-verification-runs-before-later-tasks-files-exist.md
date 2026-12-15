---
id: TASK-277
parent: STORY-028
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: in-progress
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-15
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

# Post-task verification runs before later tasks' files exist

## Context

Found in TASK-274's live run (2026-12-14, project `handoff-users-2`). After a task is Done,
`Drake.RunPostTaskVerificationAsync` runs every Critical verification step from Wyrm's recommendations in the workspace.
Those steps cover the whole project: here Wyrm wrote `python -m py_compile users_api.py users_page.py`. It ran when
`[backend-1]` finished, before `[frontend-1]` had written `users_page.py`, so it failed with
`[Errno 2] No such file or directory: 'users_page.py'` and the log read "Post-task verification FAILED for task
d8d5f2e2". The task stayed Done (a failure here only logs), so the warning is noise that hides a real failure, and
every multi-task project raises it after each early task.

The only relevance check today is for `tsc` (skipped with no `.ts` files or no `tsconfig.json`).

## Acceptance criteria

- [ ] A Critical step that names a file (a path with an extension in its command) which does not exist in its working
      directory yet is skipped after a task, logged at Debug as not yet applicable, and never reported as a failure.
- [ ] A step whose named files all exist runs as today, and its failure is logged as today.
- [ ] A step that names no file runs as today.
- [ ] Tests: the `handoff-users-2` case (one of two named files missing) is skipped; with both present a syntax error
      is reported as a failure.

## Out of scope

- The project-wide verification (`WyvernVerificationService`) after all tasks are done, which keeps running every step.
- Changing what Wyrm writes as verification steps.

## Human test plan

N/A — fully covered by automated tests: the decision is which steps run given which files exist, which a unit test
reproduces exactly; the live case is recorded above.

## Implementation plan

1. In `RunPostTaskVerificationAsync`, before starting a step, read the file names its command names (tokens with a file
   extension, not options or URLs) and skip the step when any is missing under its working directory, at Debug.
   Keep the helper static (`VerificationStepApplies(command, workDir)`) so it is tested without a process.
2. Unit tests for the helper: both present, one missing, none named, a glob or option token not read as a file.
3. Full suite; no live run needed (N/A above).
