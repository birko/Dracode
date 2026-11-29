---
id: TASK-233
parent: STORY-042
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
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

- [ ] Approving a specification (Dragon, and any REST route that approves) records `SpecificationApproved` under the
      specification's stable id (TASK-226), naming who approved
- [ ] The history tool lists it in order with the other events

## Out of scope

- Recording decision-ledger verdicts (TASK-214) in the history; the ledger keeps its own

## Human test plan

- [ ] On a throwaway server, approve a specification through Dragon and ask for its history: the approval is listed

## Implementation plan

_Populated by `/tasks plan TASK-233` — leave empty until then._
