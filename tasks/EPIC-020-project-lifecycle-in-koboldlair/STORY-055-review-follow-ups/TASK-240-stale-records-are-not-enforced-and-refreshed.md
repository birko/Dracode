---
id: TASK-240
parent: STORY-055
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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

- [x] The conventions checker (and any reader that enforces records) leaves out a record whose `source` is not in the
      current specification; a test pins it, red today
- [x] A specification change (Dragon, REST; a definition does not re-analyse, as TASK-207 decided) re-runs Wyrm's records for a project with the
      layer on. The stale record is retired with a reason (never deleted), and a new rule from the change is added.
- [x] `conventions.md` and the guide's conventions block follow (the lifecycle layer refresh)

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] On a throwaway server, change a rule in a specification (e.g. add a payment method): the next finished task
      that follows the new rule passes the conventions checker, and `conventions.md` shows the old rule retired

## Implementation plan

1. `ProjectConventions.InForce(document, specification)`: the active records whose quoted source the specification still
   holds, matched as `Merge` matches a draft's quote (list markers stripped, whitespace normalised). The conventions
   checker reads only those, against `specification.md` plus the features' names and descriptions (what Wyrm read). A
   folder with no specification keeps every active record, as before.
2. `ProjectService.RouteChangedSpecificationThroughWyrm`: on a layer-on project, a changed specification's
   re-analysis (`WyvernProcessingService.ReanalyzeModifiedProjectAsync`) puts it back to New. Wyrm takes it up,
   refreshes its records (retiring with a reason, adding what is new) and its recommendation, and Wyvern then
   analyses as usual. A project without the layer is re-analysed at once, as before.
3. Decided by the person while building: the REST `PUT /projects/{id}/specification` marks the specification modified,
   as Dragon's update does. It was never re-analysed before. A definition (TASK-207) still does not re-analyse; its
   rules refresh at the next change, and a stale one is not enforced meanwhile.

## Notes

- Tests: `RecordsFollowTheSpecificationTests` (in force; routing on and off), `ConventionsCheckerTests` (a record whose
  source left is not enforced; all left, no model call), `ResourceEndpointsTests` (REST marks modified). Full suite 871
  before the REST change; the REST tests pass with it.
- Human test (throwaway server, live model, `diner-orders`): a REST change marked the specification modified and
  routed it through Wyrm ("Wyrm refreshes its records before the re-analysis"). Wyrm retired `CONV-7` ("The
  specification now supports three payment methods …") and the card-only `DEC-2`, and added `CONV-13` (cash, card,
  contactless phone). `conventions.md` lists `CONV-7` under Retired.
