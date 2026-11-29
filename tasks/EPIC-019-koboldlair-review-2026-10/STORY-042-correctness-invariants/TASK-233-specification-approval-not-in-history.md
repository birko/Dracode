---
id: TASK-233
parent: STORY-042
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-047]
pr: null
github-issue: null
jira-key: null
---

# A specification's approval is never recorded in its history

## Context

Found 2026-11-28 in TASK-226's human test. Dragon, reading `diner-orders`' history, said that no approval event
existed. That is true: `SpecificationEventService.RecordSpecificationApprovedAsync` exists, but nothing calls it.
Approving goes through Sage's `approve_specification` (`ProjectApprovalTool` → `ProjectService.ApproveProject`) and
leaves no trace in the history. The history tool already formats `SpecificationApproved` ("By: …").

## Acceptance criteria

- [x] Approving a specification (Dragon, and any REST route that approves) records `SpecificationApproved` under the
      specification's stable id (TASK-226), naming who approved
- [x] The history tool lists it in order with the other events

## Out of scope

- Recording decision-ledger verdicts (TASK-214) in the history; the ledger keeps its own

## Human test plan

- [x] On a throwaway server, approve a specification through Dragon and ask for its history: the approval is listed

## Implementation plan

1. `ProjectService.ApproveProjectAsync(projectId, approvedBy)` records `SpecificationApproved` after the status change
   (`RecordApprovalAsync`): the specification is read from the project's path, its id settled
   (`SpecificationService.EnsureIdAsync`, TASK-226), and the event appended. A failure is logged; the approval stands.
2. `ProjectService.SpecificationEvents`, set at startup in Program.cs beside the id mirror.
3. Dragon's `approve_specification` passes the session's person (`OwnerSub`, "Dragon" when there is none). It is the
   only approval route; there is no REST one.

## Notes

- Test: `SpecificationHistoryTests.Approving_a_specification_records_who_approved_it_in_its_history` (the history
  tool lists "By: …"). Full suite 860 passed, 1 failed: the known `StatsEndpointsTests` failure, TASK-235, waiting on
  Birko.
- Human test (throwaway server, live model): a project made through REST (Prototype) and approved through Dragon. The
  store holds `SpecificationApproved` with `approvedBy: human214`, and the reply's receipt read
  "Changed: Sage: approve_specification (tea-timer)."
- Seen again: Dragon's first two replies about the project ran no tool, yet one claimed `list_projects` "returns no
  tea-timer". The receipt showed no source and "Nothing was changed.", which is what TASK-234's receipt is for. Its prose
  still claimed a check it never made.
