---
id: TASK-111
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

# Use the framework GitHub web sign-in helpers and loopback bypass; delete the local copies

## Context

GitHub web sign-in uses DraCode's own `OAuthStateStore` (51 lines), `GitHubTokenExchanger` (57) and `GitHubUserInfoClient` (62),
and daemon mode its own `DaemonLoopback` (65). Birko TASK-521 / TASK-522 move them into the framework.

Framework side: Birko TASK-521, TASK-522 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.
Both are done in Birko (checked 2026-11-22, while TASK-056 built the web sign-in on the local pieces), so this task
can start.

## Acceptance criteria

- [x] `GitHubAuthEndpoints` / `GitHubFederationService` use the framework state store, exchanger and user-info client; the allowlist and user provisioning stay in DraCode
- [x] Daemon loopback bypass uses the framework option; `DaemonLoopback.cs` is deleted
- [x] `GitHubFederationTests`, `DragonWebSocketAuthTests` and the loopback tests in `JwtMiddlewareTests` stay green

## Out of scope

- The framework change itself (Birko TASK-521, TASK-522)

## Human test plan

N/A — covered by the existing auth tests.

## Implementation plan

Decided with the user 2026-12-02:

- **State binding.** `/auth/github/login` sets `kl_github_signin` (32 random bytes, hex): HttpOnly, SameSite=Lax (GitHub's
  redirect back is a top-level GET), Secure on https, path `/auth/github`, five minutes. The state is created bound to
  it and lives five minutes (DraCode's lifetime kept, not Birko's 10). The callback deletes the cookie and refuses a
  missing cookie or a state the store will not give for it.
- **Loopback switch.** Stays `Authentication:Daemon:LoopbackBypass`; Program.cs copies it onto Birko's
  `BirkoSecurityOptions.LoopbackBypass` after the host is built (so a test host's configuration counts) and calls
  `UseBirkoLoopbackBypass()` between authentication and authorization.
- **Email.** Default scope `read:user user:email`; a null public email falls back to the verified primary one, and a
  refused lookup (an app still on `read:user`) signs in with no email.

Steps: tests first (red: compile), then the endpoints, the federation service, the registrations, the four local files
deleted (`DaemonAuthOptions` kept in its own file).

## Notes

- **Done 2026-12-02.**
  - `IOAuthStateStore` (`InMemoryOAuthStateStore`, five minutes, the host's `TimeProvider`), `IOAuthCodeExchanger`
    (`OAuthCodeExchanger` over `GitHubAuthEndpoints.WebFlowSettings`, i.e. `GitHubOAuthProvider.CreateWebFlowSettings`)
    and `IGitHubUserClient` (`GitHubUserClient`), both over the named `github` HttpClient with DraCode's User-Agent.
  - Deleted: `OAuthStateStore.cs`, `GitHubTokenExchanger.cs`, `GitHubUserInfoClient.cs`, `DaemonLoopback.cs`.
  - An exchange GitHub refuses (`OAuthException`, or a network failure) is a 400 `code_exchange_failed`.
- **Two behaviours change, both fixes from Birko TASK-521/522.**
  - Login CSRF: a state used to be redeemable by any browser. Now only the browser that started the sign-in can use it.
  - The bypass used to be decided once from the configured URLs. Those could say loopback while Kestrel listened on
    every interface. Now it is decided per request from the addresses actually bound.
- **Tests.**
  - `GitHubFederationTests` has 15 tests: 4 new on the service and 7 on the endpoints. The endpoint tests cover login,
    the cookie, a state from another browser, a state used twice, five minutes, an unknown state and a refused code.
  - `LoopbackBypassKestrelTests` has 3, on real Kestrel: on and loopback, off, and on but bound to every interface.
    They replace `DaemonLoopbackTests` and the TestServer bypass test, which judged the configured URLs.
  - Mutations: an unbound state fails the CSRF test, 10 minutes fails the lifetime test, a bypass flag left uncopied
    fails the loopback test, and no primary-email fallback fails its test.
  - The CSRF test first passed the unbound mutation, because its victim had no cookie at all. It now also tries a
    victim holding a cookie of its own.
  - Full suite 945/945, against Birko f9af94fb (local).
- **Live check** on a throwaway server (Testing, port 57216, bypass on, GitHub with dummy credentials):
  - `whoami` without a token returned 200, and the startup warning was logged.
  - `/auth/github/login` returned a 302 to GitHub with `scope=read:user user:email`, and set the cookie as decided.
  - A callback without the cookie returned `invalid_state`.
  - A callback with the cookie passed the state check, and GitHub's refusal of the dummy code came back as a 400.
