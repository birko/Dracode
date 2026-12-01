---
id: TASK-242
parent: STORY-056
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-01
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

# Each acceptance criterion becomes test work, cheapest layer first, and the verify gate checks it

## Context

FEATURE-078 D15, approved by the owner on 2026-12-01 (deferred until the verify gate, D8, shipped). Tasks now carry
acceptance criteria and a human test plan (TASK-238), and the verify gate runs on layer-on projects (TASK-237). This
decision closes the loop: every criterion gets matching test work at the cheapest layer that can check it, and the
gate holds a task back whose criteria are not covered.

## Acceptance criteria

- [ ] Wyvern's analysis maps each task's acceptance criteria to test work. An automated test (unit before
      integration before end-to-end) covers what a test can check; the human test plan covers the rest. The map is
      kept with the task.
- [ ] The verify gate (a checker, D10) reports a criterion with neither a test nor a human step, naming the criterion
- [ ] A project without the lifecycle layer is unchanged

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [ ] On a throwaway server with the live model, a small project's tasks each list their criteria with the test or
      step that covers each; a task finished without a test for a testable criterion is sent back naming it

## Implementation plan

_Populated by `/tasks plan TASK-242` — leave empty until then._
