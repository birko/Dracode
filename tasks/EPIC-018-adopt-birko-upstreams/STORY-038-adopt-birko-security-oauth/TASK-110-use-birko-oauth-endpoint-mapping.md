---
id: TASK-110
parent: STORY-038
feature: FEATURE-019
status: done
priority: P3
assignee: ai
created: 2026-10-07
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Use the framework OAuth endpoint mapping and client-credentials hook; delete OAuthEndpoints and ServiceAccountTokenIssuer

## Context

`DraCode.KoboldLair.Server/Auth/OAuthEndpoints.cs` (267 lines) maps the Birko OAuth handlers to routes by hand, and
`ServiceAccountTokenIssuer.cs` (97) replaces the `client_credentials` grant only to shape the token. `Program.cs` also notes
that a space-delimited `scope` is read as one permission. Birko TASK-519 / TASK-520 cover all three.

Framework side: Birko TASK-519, TASK-520 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] The OAuth routes come from the framework mapping; service-account tokens keep `sub = service:<name>` and their permission scope through the framework hook
- [x] `OAuthEndpoints.cs` and `ServiceAccountTokenIssuer.cs` are deleted (or reduced to the DraCode hook)
- [x] The space-delimited-scope note in `Program.cs` is removed once the framework reads both forms
- [x] `ServiceAccountTests`, OAuth server tests and `JwtMiddlewareTests` stay green

## Out of scope

- The framework change itself (Birko TASK-519, TASK-520)

## Human test plan

N/A — covered by the existing auth tests.

## Implementation plan

- **Routes.** Every OAuth route comes from Birko's `MapOAuthServer`.
- **Tokens.** Service-account tokens are shaped by Birko's `client_credentials` hook (`ShapeClientCredentialsToken`).
- **Registration owner.** Decided with the user 2026-12-03: ask Birko for a hook after a client is registered rather
  than keep DraCode's own `/register`. Birko TASK-1059 added `OnClientRegistered` (commit d3e00c69).

## Notes

- **Done 2026-12-03.**
  - `OAuthEndpoints.cs` and `ServiceAccountTokenIssuer.cs` are deleted. `Auth/ServiceAccounts.cs` holds the two hooks:
    `ShapeToken` (`sub = service:<name>`, a `name` claim) and `RecordOwnerAsync` (the `ServiceKeyRegistry` owner).
  - Registration is gated by `ConfigureRegistration` (`manage_users`).
  - The scope claim is now space-delimited, as OAuth writes it. `ClaimsCurrentUser` splits it (Birko TASK-520).
    `Program.cs`'s comment states that behaviour; the limitation note it replaced was already gone.
- **Changes callers see.**
  - `/token` answers carry `Cache-Control: no-store`.
  - A wrong client secret sent with HTTP Basic is a 401 with `WWW-Authenticate: Basic`, where it was a 400. Body
    credentials stay 400.
  - `/register` accepts `client_type` as a string.
  - A service token's lifetime is `Authentication:OAuth:AccessTokenLifetimeSeconds` (3600) instead of the JWT
    `ExpirationMinutes` (60). Both default to an hour.
- **Tests.**
  - `ServiceAccountTests` (+4): two permissions each enforced, with the `name` claim; `no-store`; Basic with a wrong
    secret is a 401 with a challenge (red before); Basic with the right secret gets a token.
  - Mutations, 4, each killed: the token hook unset, no `name` claim, no owner hook, registration not admin-only.
  - Full suite 1035/1035; the solution builds.
- **Human test.** N/A, as planned.
