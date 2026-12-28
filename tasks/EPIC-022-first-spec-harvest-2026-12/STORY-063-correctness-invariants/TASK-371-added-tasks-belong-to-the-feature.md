---
id: TASK-371
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-28
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-127]
pr: null
github-issue: null
jira-key: null
---

# A task added to a feature's work belongs to that feature

## Context

SH-127 of the first spec harvest, and two more cases found while fixing TASK-351. A fix task, a part of a split task and a
dependency added by a refinement were created without the feature of the task they come from. Each then worked on `main`,
where the unmerged feature's files are not, and its commit was missing from the feature's branch.

## Acceptance criteria

- [x] A fix task, a split part and an added dependency carry the feature of the task they come from, in the task file and the store
- [x] A fix task's commit lands in its feature's branch, which is offered for merging only once the fix is done
- [x] A fix task that failed does not hold back a feature whose own tasks are done
- [x] The changelog's "(in part)" still looks only at the feature's own tasks

## Out of scope

- Tasks added before this change: they stay without a feature

## Human test plan

N/A — covered by `FeatureCompletionTests` (a real repository), `TaskRefinementTests` and `ProjectChangelogTests`.
