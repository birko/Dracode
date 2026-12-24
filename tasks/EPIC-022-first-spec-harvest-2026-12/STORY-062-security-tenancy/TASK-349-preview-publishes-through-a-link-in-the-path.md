---
id: TASK-349
parent: STORY-062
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
findings: [SH-199]
pr: 280
github-issue: null
jira-key: null
---

# A preview can publish files outside the workspace through a link in the folder path

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-199.** `DraCode.KoboldLair/Services/PreviewService.cs:102`. IsInside compares paths as text, and IsLink checks
  only the last folder. If the workspace holds a link `out` pointing outside it, publishing `out/site` passes both
  checks when the target has site/index.html, and Collect copies those outside files to the public preview. Only a
  link as the last folder or below it is refused or skipped.

## Acceptance criteria

- [x] A folder reached through a link anywhere between the workspace and it is refused
- [x] Tests: a link in the middle of the path, and as the last folder (skipped where links cannot be made)

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-349` — leave empty until then._
