---
id: TASK-348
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
findings: [SH-155, SH-156]
pr: 282
github-issue: null
jira-key: null
---

# An approved device code can be redeemed repeatedly, for more than its approver holds

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-155.** `Birko.Framework/Birko.Security.OAuth.Server/Endpoints/Token/TokenEndpointHandler.cs:368`. The
  Authorized branch issues a token pair without consuming or marking the record. Polling /token again with the same
  device_code at least 5 seconds later returns another access and refresh token pair, for up to 600 seconds after the
  code was issued.
- **SH-156.**
  `Birko.Framework/Birko.Security.OAuth.Server/Endpoints/DeviceAuthorization/DeviceAuthorizationHandler.cs:87`. The
  device token's scope is narrowed only to the client's allowed scopes (line 51), and approval records only the user
  id. If an admin registered a device client allowing manage_config or view_all, any person with the role `user` who
  approves a code gets a token carrying those permissions. DraCode enforces only the token's scope.

The code is Birko.Framework's (`Birko.Security.OAuth.Server`), so the fix goes there first; file its task in that tree
when this one is picked. The approve route passes only the user's id today.

## Acceptance criteria

- [x] A device code gives tokens once; a second redemption is refused
- [x] A device token never carries a permission its approver does not hold
- [x] Tests for both, two redemptions at the same moment included

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-348` — leave empty until then._
