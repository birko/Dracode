---
id: TASK-279
parent: EPIC-001
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: in-progress
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-15
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-057]
pr: null
github-issue: null
jira-key: null
---

# With sign-in on and no client origin set, CORS refuses the local web client

## Context

Found in TASK-276's human test (2026-12-15): a server with sign-in on (JWT) and no `KoboldLair:Network:ClientOrigins`,
with the web client at `http://localhost:57088`. Every REST call from the browser failed ("Failed to fetch", the home
page said "The server answered 0"): the preflight came back with no `Access-Control-Allow-Origin`.

CLAUDE.md (TASK-275) says that with sign-in on, CORS allows `ClientOrigins`; with none set, the origin of GitHub's
`PostLoginRedirectUri`; with neither, loopback origins only. The third case never happens with the shipped settings:
`appsettings.json` sets `Authentication:GitHub:PostLoginRedirectUri` to `https://localhost:57085/`, and
`PublicAccess.AllowedOrigins` (`DraCode.KoboldLair.Server/Auth/PublicAccess.cs`) falls back to it whether or not GitHub
sign-in is on. So the allowed set is `{ https://localhost:57085 }`, which is the server's own HTTPS port, not the client,
and `IsOriginAllowed` never reaches its loopback rule. The startup warning ("no client origin is configured… loopback
origins only") is not logged either, since the set is not empty.

Setting `KoboldLair__Network__ClientOrigins=http://localhost:57088` worked around it.

## Acceptance criteria

- [x] With sign-in on, no `ClientOrigins`, and the shipped `appsettings.json`, a request from `http://localhost:57088`
      (any loopback origin) passes CORS.
- [x] GitHub's `PostLoginRedirectUri` decides the allowed origin only when GitHub sign-in is on and it names the client
      (or the shipped default no longer names the server's own port): settle which, and say why in the task.
- [x] `ClientOrigins`, when set, is still the only list allowed; a non-loopback origin is still refused with none set.
- [x] Tests in `PublicAccessTests` (or the CORS tests TASK-275 added) for the shipped-defaults case, failing before the fix.
- [x] CLAUDE.md's "On a public URL" CORS line matches what the server does.

## Out of scope

- The open-access guard and trusted proxies (TASK-275's other parts).
- The compose file's URLs, which set the redirect to the client's URL already.

## Human test plan

- [x] A throwaway server in Testing with sign-in on and no `ClientOrigins`, the web client on `http://localhost:57088`:
      the home page lists the projects. Expected: no CORS error in the console.
  - **Passed 2026-12-15:** a container on this build, sign-in on, the shipped GitHub section, no `ClientOrigins`; the
    client on 57088. The preflight answers `Access-Control-Allow-Origin: http://localhost:57088`, the startup warning
    "no client origin is configured" is logged, and the home page lists the 8 projects. Two "Failed to fetch" lines
    (`needs-you`, `notifications`) appear at page load only; the same requests answer 200 from the page and on every
    later poll, so they are not CORS.

## Implementation plan

Settled (criterion 2): the redirect decides the allowed origin only when GitHub sign-in is on. It is GitHub's setting,
and it names where a GitHub sign-in lands; with GitHub sign-in off it describes nothing, and the shipped value (the
server's own port) shows a value left at its default should not choose the CORS origin. The shipped default itself is
left alone: it is GitHub sign-in's business, compose already overrides it, and changing it is outside this task.

1. `PublicAccess.AllowedOrigins`: fall back to `PostLoginRedirectUri`'s origin only when `gitHub.Enabled`.
2. Tests in `PublicAccessTests`: the shipped defaults (GitHub off, redirect `https://localhost:57085/`) allow
   `http://localhost:57088` and refuse a non-loopback origin; GitHub on with no client origins still allows the
   redirect's origin only; the existing tests keep passing (the redirect test sets `Enabled`).
3. A host-level check: a test server with sign-in on and the shipped GitHub section answers a preflight from
   `http://localhost:57088` with `Access-Control-Allow-Origin`, if an existing CORS host test makes that cheap.
4. CLAUDE.md's CORS line: "the origin of GitHub's `PostLoginRedirectUri`, when GitHub sign-in is on".
5. Human test: the throwaway container with sign-in on, no `ClientOrigins`, the client on 57088 lists the projects.
