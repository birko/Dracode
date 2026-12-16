---
id: TASK-275
parent: EPIC-001
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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
pr: 202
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

- [x] The public addresses (server URL, client URL, GitHub callback, post-login redirect, device verification URL)
      come from `.env` / configuration; compose and `.env.example` carry them, nothing public is hard-coded.
- [x] The allowlist takes several GitHub ids (a list in `.env`).
- [x] CORS allows only the configured client origin(s) when sign-in is on.
- [x] Behind a reverse proxy (`KoboldLair:Network:TrustedProxies` or the like), forwarded headers are honoured: the
      cookie is `Secure` and redirects are https.
- [x] A server bound to a non-loopback address with sign-in off refuses to start (or every request is refused) unless
      an explicit setting says it is meant to be open; the message names the setting. A local run (loopback) and the
      daemon are unchanged.
- [x] Tests for each; CLAUDE.md's sign-in section and the compose comments updated.

## Out of scope

- Sign-in methods other than GitHub (decided: GitHub).
- The godzilla stack itself, TLS certificates and the proxy: TASK-253.

## Human test plan

- [x] On a non-loopback address with sign-in on, behind a TLS proxy: a signed-out browser goes to `/login`; a GitHub
      account not on the allowlist is refused; one on it gets in and lands on the client URL; the binding cookie is
      `Secure`.
  - **Passed 2026-12-16:** `docker compose` (server and client images built from this checkout, server on `0.0.0.0:8080`
    in its container) behind Caddy with its local certificate (`https://localhost:8443` → server,
    `https://localhost:8444` → client), `KOBOLDLAIR_TRUSTED_PROXIES=172.16.0.0/12` (the compose network was
    `172.22.0.0/16`), a dedicated GitHub OAuth app. Signed out, the client sent the browser to its sign-in page; the
    protected API answered 401. With the allowlist `1`, signing in as `birko` (id 1064302) was refused:
    `{"error":"forbidden","detail":"GitHub user birko (id 1064302) is not permitted to sign in."}`. With the allowlist
    `1064302` (server recreated), the same sign-in got in and landed on `https://localhost:8444/`. `/auth/github/login`
    through the proxy redirected to GitHub with `redirect_uri=https://localhost:8443/auth/github/callback` and set
    `kl_github_signin` with `secure; samesite=lax; httponly`; the same request straight to the server port (no
    forwarded headers believed) set it without `secure`.
- [x] The same server with sign-in off refuses to start, naming the setting.
  - **Passed 2026-12-14:** a throwaway server (Testing, scratch projects folder) on `--urls http://0.0.0.0:57999` with
    sign-in off logged "Refusing to run: …", naming `Authentication:Jwt:Enabled` and
    `KoboldLair:Network:AllowOpenAccess`, and exited 1 by itself; the same on `127.0.0.1:57998` answered `GET /` 200 and
    ran until stopped.

## Implementation plan

1. **`KoboldLair:Network` options** (`DraCode.KoboldLair.Server/Auth/NetworkOptions.cs`): `TrustedProxies` and
   `ClientOrigins` (comma-separated strings, so one `.env` line carries a list; blanks skipped) and
   `AllowOpenAccess` (bool, off). A small parser turns a URL into its origin (`scheme://host[:port]`).
2. **Allowlist from a list**: `Authentication:GitHub:AllowedGitHubIdsCsv` (comma-separated), merged into
   `AllowedGitHubIds` at startup; a non-number refuses to start, naming the setting. `GitHubFederationService` reads
   the merged list unchanged.
3. **Forwarded headers**: Birko's `AddBirkoForwardedHeaders` (Birko.Security.AspNetCore, already imported), bound
   from `Birko:ForwardedHeaders` plus the entries of `KoboldLair:Network:TrustedProxies`. Its middleware runs first, so
   `Request.IsHttps` is true behind a TLS proxy and the sign-in cookie (`Secure = IsHttps`) is Secure. Nothing listed
   trusts nobody (today's behaviour).
4. **CORS**: with JWT off, any origin as now (a local run). With JWT on, only `ClientOrigins`; none configured falls
   back to the origin of `Authentication:GitHub:PostLoginRedirectUri`, and with neither, loopback origins only
   (a local run with sign-in on), with a startup warning.
5. **Open-access guard** (`OpenAccessGuard`): with JWT off, not a daemon, and `AllowOpenAccess` off, the bound
   addresses (`IServerAddressesFeature`, as Birko's loopback bypass reads them) decide. Any non-loopback address:
   every request gets 503 naming `Authentication:Jwt:Enabled` and `KoboldLair:Network:AllowOpenAccess`, and at
   `ApplicationStarted` the host logs it as critical, sets exit code 1 and stops. No known address (a test server)
   is left alone. A loopback run and the daemon are unchanged.
6. **Compose and `.env.example`**: `KOBOLDLAIR_SERVER_URL`, `KOBOLDLAIR_CLIENT_URL` (defaults: the localhost ports)
   feed the GitHub callback, post-login redirect, the client's `ServerUrl`, `ClientOrigins` and the device
   verification URL; `KOBOLDLAIR_GITHUB_ALLOWED_IDS` (comma-separated) replaces `KOBOLDLAIR_GITHUB_ALLOWED_ID`;
   `KOBOLDLAIR_TRUSTED_PROXIES` optional.
7. **Tests**: allowlist parsing (list, blanks, a bad entry), origin parsing and the CORS policy (allowed, refused,
   fallbacks), forwarded proto making the request https and the cookie Secure, the guard on real Kestrel (any-IP with
   JWT off is refused and stops; loopback, `AllowOpenAccess` and JWT on are not).
8. **Docs**: CLAUDE.md's sign-in section; compose comments.

## Notes

- 2026-12-14: built as planned (`Auth/PublicAccess.cs`, `PublicAccessTests`, 35 tests). Full suite 1463/1463. The guard
  and CORS tests fail with the change taken out. Behind-a-proxy forwarding is tested on a host with
  `AddKoboldLairForwardedHeaders` (a test host's settings arrive after `Program` registers it); the cookie's `Secure`
  follows `IsHttps`, tested on `/auth/github/login` over https.
- The first human step needs a real GitHub OAuth app, a TLS proxy and an address beyond loopback. It ran locally in
  Docker on 2026-12-16 (above), so it no longer waits on the godzilla setup (TASK-253).
