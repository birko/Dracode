---
id: TASK-240
parent: STORY-055
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-01
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-050]
pr: null
github-issue: null
jira-key: null
---

# A lasting record whose source left the specification is not enforced, and a changed specification refreshes the records

## Context

Found 2026-12-01 in TASK-237's live test. On `diner-orders`, the conventions checker (TASK-219) held back correct
work. A task added contactless payment, which the person approved (FEATURE-078 D1, TASK-214), and the checker cited
`CONV-7: Only cash and card are valid payment methods`. That record quotes "cash or card — only these two", a line the
specification's 29 Nov version no longer has. Wyrm's lasting records (TASK-215, D7) were saved on 28 Nov and never
refreshed: Wyrm runs only for a new project, and a changed specification re-runs Wyvern, not Wyrm.
`ProjectConventions.Merge` already drops a draft whose quote is not in the specification, but only when Wyrm runs.

Decided by the person: both of these.
- A record whose quoted source is not in the current specification is not enforced. This is deterministic, needs no
  model call, and applies at once.
- A specification change re-runs Wyrm's records. The stale record is retired with a reason, and the new rule is
  added.

## Acceptance criteria

- [ ] The conventions checker (and any reader that enforces records) leaves out a record whose `source` is not in the
      current specification; a test pins it, red today
- [ ] A specification change (any route: Dragon, REST, a definition) re-runs Wyrm's records for a project with the
      layer on. The stale record is retired with a reason (never deleted), and a new rule from the change is added.
- [ ] `conventions.md` and the guide's conventions block follow (the lifecycle layer refresh)

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [ ] On a throwaway server, change a rule in a specification (e.g. add a payment method): the next finished task
      that follows the new rule passes the conventions checker, and `conventions.md` shows the old rule retired

## Implementation plan

_Populated by `/tasks plan TASK-240` — leave empty until then._
