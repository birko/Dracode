---
id: TASK-275
parent: EPIC-001
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-14
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: [TASK-253]
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Sign-in on a public URL

## Context

KoboldLair goes on a public URL with godzilla (TASK-253). The person's concern (2026-12-14): started as it is, it lets
anyone in, and a stranger could prompt Dragon and run Kobolds on the person's providers. Decided: **GitHub sign-in**,
which already exists, required on any public run.

What exists: the client's `/login` (`kobold-login-view`, "Sign in with GitHub" → `/auth/github/login`); protected
routes redirect there when `/api/config` says `authRequired`; GitHub web sign-in with an allowlist
(`GitHubFederationService`, `Authentication:GitHub:AllowedGitHubIds`), JWT with refresh, the OAuth server. Defaults
are all off (`appsettings.json`: Jwt, OAuth, GitHub `Enabled: false`; the client's `AuthRequired: false`), which is
right for a local run. `docker-compose.yml` turns Jwt, GitHub and `AuthRequired` on.

Gaps for a public URL:
- The sign-in addresses are hard-coded to localhost in `docker-compose.yml` (`RedirectUri`, `PostLoginRedirectUri`,
  `ServerUrl`: `http://localhost:57087/57088`), not set from `.env`.
- The allowlist takes one GitHub id (`AllowedGitHubIds__0` from `KOBOLDLAIR_GITHUB_ALLOWED_ID`).
- CORS allows any origin (`Program.cs` ~966).
- No forwarded headers: behind a TLS proxy `Request.IsHttps` is false, so the sign-in binding cookie is not `Secure`
  and redirects are built as http.
- OAuth's `DeviceVerificationUri` defaults to `https://localhost/device`.
- Nothing stops a server listening beyond loopback with sign-in off: a misconfigured public run is open with no
  warning.

## Acceptance criteria

- [ ] The public addresses (server URL, client URL, GitHub callback, post-login redirect, device verification URL)
      come from `.env` / configuration; compose and `.env.example` carry them, nothing public is hard-coded.
- [ ] The allowlist takes several GitHub ids (a list in `.env`).
- [ ] CORS allows only the configured client origin(s) when sign-in is on.
- [ ] Behind a reverse proxy (`KoboldLair:Network:TrustedProxies` or the like), forwarded headers are honoured: the
      cookie is `Secure` and redirects are https.
- [ ] A server bound to a non-loopback address with sign-in off refuses to start (or every request is refused) unless
      an explicit setting says it is meant to be open; the message names the setting. A local run (loopback) and the
      daemon are unchanged.
- [ ] Tests for each; CLAUDE.md's sign-in section and the compose comments updated.

## Out of scope

- Sign-in methods other than GitHub (decided: GitHub).
- The godzilla stack itself, TLS certificates and the proxy: TASK-253.

## Human test plan

- [ ] On a non-loopback address with sign-in on, behind a TLS proxy: a signed-out browser goes to `/login`; a GitHub
      account not on the allowlist is refused; one on it gets in and lands on the client URL; the binding cookie is
      `Secure`.
- [ ] The same server with sign-in off refuses to start, naming the setting.

## Implementation plan

_Populated by `/tasks plan TASK-275` — leave empty until then._
