---
id: TASK-347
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
findings: [SH-25]
pr: 277
github-issue: null
jira-key: null
---

# A loose name match can put a new specification in someone else's project folder

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-25.** `DraCode.KoboldLair.Server/Services/DragonService.cs:841`. Project 'shop' exists and the person asks for
  a new project 'shop-admin'. FindProjectByName matches by containment over all projects of all owners, so the folder
  of 'shop' is returned and create fails with "Specification 'shop-admin' already exists" (or writes into 'shop' when
  it has no spec).

`FindProjectByName` has other callers (Warden's tools among them); check what each needs before changing it.

## Acceptance criteria

- [x] A new project whose name only contains, or is contained in, an existing name gets a folder of its own
- [x] A match never resolves to a project the caller cannot see
- [x] Tests: `shop` beside `shop-admin`, for one owner and for two

## Out of scope

- SH-22, the new-specification check that looks at every project folder, is unverified: [[TASK-359]]

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-347` — leave empty until then._
