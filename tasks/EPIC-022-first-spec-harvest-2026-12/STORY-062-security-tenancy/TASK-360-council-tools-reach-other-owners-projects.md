---
id: TASK-360
parent: STORY-062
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
findings: [SH-8, SH-22, SH-28, SH-36, SH-58, SH-75, SH-97, SH-164, SH-188, SH-228]
pr: 277
github-issue: null
jira-key: null
---

# Dragon's council tools reach other owners' projects

## Context

Raised by the first spec harvest, confirmed by reading the code on 2026-12-23 and by tests that fail without the fix. The
council's callbacks and tools looked projects up through `ProjectService`, over every owner's, so a signed-in person could
read, change, cancel, reset or delete another's project by naming it. Found on the way: `manage_external_paths` passed an
unknown id through, and a new or imported project with a name in use landed in that project's folder.

## Acceptance criteria

- [x] Every council tool answers another owner's project, by name or id, like one that does not exist, and changes nothing
- [x] Lists, task ids and the cost report reach only the caller's projects; budgets and rate limits are an admin's
- [x] An unknown name creates no folder; Sentinel works in an imported project's own repository
- [x] A session never picks up a specification another person wrote meanwhile
- [x] Tests: owner, non-owner, admin, through the tools a session really gets

## Out of scope

- The loose name match itself: [[TASK-347]], fixed in the same pull request
- What a caller who may only look can change: [[TASK-361]]
- The rest of SH-22: two sessions of one person can still pick up each other's specification

## Human test plan

N/A — covered by `CouncilAccessTests`.
