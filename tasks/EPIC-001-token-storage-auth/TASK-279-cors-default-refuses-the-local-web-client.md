---
id: TASK-279
parent: EPIC-001
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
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

- [ ] With sign-in on, no `ClientOrigins`, and the shipped `appsettings.json`, a request from `http://localhost:57088`
      (any loopback origin) passes CORS.
- [ ] GitHub's `PostLoginRedirectUri` decides the allowed origin only when GitHub sign-in is on and it names the client
      (or the shipped default no longer names the server's own port): settle which, and say why in the task.
- [ ] `ClientOrigins`, when set, is still the only list allowed; a non-loopback origin is still refused with none set.
- [ ] Tests in `PublicAccessTests` (or the CORS tests TASK-275 added) for the shipped-defaults case, failing before the fix.
- [ ] CLAUDE.md's "On a public URL" CORS line matches what the server does.

## Out of scope

- The open-access guard and trusted proxies (TASK-275's other parts).
- The compose file's URLs, which set the redirect to the client's URL already.

## Human test plan

- [ ] A throwaway server in Testing with sign-in on and no `ClientOrigins`, the web client on `http://localhost:57088`:
      the home page lists the projects. Expected: no CORS error in the console.

## Implementation plan

_Populated by `/tasks plan TASK-279` — leave empty until then._
