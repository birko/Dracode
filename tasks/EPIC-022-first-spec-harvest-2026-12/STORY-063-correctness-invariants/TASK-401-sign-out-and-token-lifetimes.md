---
id: TASK-401
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-144, SH-151, SH-152]
pr: null
github-issue: null
jira-key: null
---

# Sign-out in one tab ends every session; dead lifetime settings

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-144 (P2).** Logging out on one tab or device can end all of the person's sessions.
  - Where: `DraCode.KoboldLair.Server/Auth/FederatedSessions.cs:139`
  - When: Signed in with two tabs open, the person signs out in one; the other tab's timed refresh ends their sessions on every device. (Two tabs each refreshing the same token, with no logout, reach the same reuse path.)
  - Needs: Authentication:Jwt and GitHub sign-in enabled (the compose setup)
  - Fix: Call server.Token.RevokeRefreshTokenAsync in RevokeAsync; sharing the auth store between tabs would cover the no-logout case.
- **SH-151 (P3).** A GitHub API failure after the code exchange is not handled by the callback.
  - Where: `DraCode.KoboldLair.Server/Auth/GitHubAuthEndpoints.cs:94`
  - When: GitHub's /user answers 403 or 5xx, or is unreachable, just after the code exchange succeeded.
  - Needs: GitHub sign-in enabled
  - Fix: Catch OAuthException and HttpRequestException around FederateAsync and answer a named error.
- **SH-152 (P3).** Authentication:Jwt:ExpirationMinutes and RefreshExpirationDays have no effect on issued tokens.
  - Where: `DraCode.KoboldLair.Server/Auth/JwtAuthenticationConfiguration.cs:33`
  - When: An operator shortens Authentication:Jwt:ExpirationMinutes or RefreshExpirationDays and tokens keep their OAuth lifetimes.
  - Needs: Sign-in enabled
  - Fix: Remove the two settings (or warn at startup when they are set) and name the OAuth ones.

## Acceptance criteria

- [ ] SH-144 no longer happens
- [ ] SH-151 no longer happens
- [ ] SH-152 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-401` — leave empty until then._
