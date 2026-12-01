---
id: TASK-139
parent: STORY-040
feature: null
status: done
priority: P3
assignee: ai
created: 2026-10-08
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Use the Birko owner-or-admin check; delete ApiOwnership

## Context

`Api/ApiOwnership.cs` (30), used ~15 times in `ResourceEndpoints.cs` and in `RunsEndpoints`.

Framework side: Birko TASK-541 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] All call sites use the framework predicate
- [x] `ApiOwnership` deleted
- [x] Ownership tests green (404 for non-owners, admin sees all)

## Out of scope

- The framework change itself (Birko TASK-541)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

1. Adopting Birko TASK-541 as it stood would have broken ownership: its `user.CanAccess(string owner)` compared
   `UserGuid` in "D" form, while DraCode's owners are raw subjects (`github:4242`, `service:<name>`, or a GUID), so every
   GitHub user and API key would have read their own projects as 404. With the user's choice (Birko first), Birko
   TASK-1035 (5860b081, by the framework session) added `ICurrentUser.Subject` (the user-id claim as written, else
   `UserGuid`) and made the string `CanAccess` compare it.
2. Every call site moved to Birko: `CallerId(u)` → `u.Subject`, `IsAdmin(u)` → `u.SeesEverything(view_all)`,
   `CanAccess(u, owner)` → `u.CanAccess(owner, view_all)` (ResourceEndpoints, RunsEndpoints, Git, Stats, Keys, Layouts,
   Budgets, Notifications, Needs you, `WebSocketCaller`). `VisibleProjects`, DraCode's listing policy, moved to
   `Api/ProjectVisibility.cs`. `ApiOwnership.cs` deleted.

## Notes

- **Tests:** 890 / 890, unchanged; the endpoint tests already use `github:` and `service:` owners and admin and
  non-owner cases. Putting Birko's old rule back in `ResourceEndpoints` alone fails 3 of its 31 tests, so they guard
  the subject comparison.
- **Human test:** N/A as planned.
- DraCode uses Birko's `ClaimsCurrentUser` with the default user-id claim (`NameIdentifier`, where the token's `sub`
  lands), so `Subject` is what `ApiOwnership.CallerId` read.
