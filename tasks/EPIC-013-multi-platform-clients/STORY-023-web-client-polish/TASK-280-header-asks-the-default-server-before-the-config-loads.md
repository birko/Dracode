---
id: TASK-280
parent: STORY-023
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
findings: [FIELD-058]
pr: null
github-issue: null
jira-key: null
---

# The header asks the default server before the client's config has loaded

## Context

Found in TASK-279's human test (2026-12-15): on every page load the console showed two "Failed to fetch" errors, for
`GET /needs-you?scope=all` and `GET /notifications?scope=all`, while the same requests answered 200 afterwards.

A throwaway Playwright check (the client host's `/api/config` answering a server URL `http://configured.test:1234`)
recorded where the page sent them:

1. `http://localhost:57087/api/v1/needs-you?scope=all`
2. `http://localhost:57087/api/v1/notifications?scope=all`
3. `http://configured.test:1234/api/v1/needs-you?scope=all`

Mechanism: `app-shell-init.ts` imports `app-shell.js`, so `<kobold-lair-shell>` renders its header (the notification
bell, the "needs you" pill) as soon as the script loads. The config is fetched only afterwards, in the
`DOMContentLoaded` handler (`await configService.init()`). Until then `configService.getConfig().serverUrl` is the
built-in default `ws://localhost:57087`, and `serverHttpOrigin()` / `createRestClient()` (`services/http.ts`) read it at
each request.

Effects wherever the client points at another server (Compose with its own `KOBOLDLAIR_SERVER_URL`, godzilla):
- the bell is empty for the first 15 s (its next poll), and the console shows two errors on every load;
- those first requests carry the signed-in person's bearer token to whatever listens on `localhost:57087` on their
  machine (another local KoboldLair, say).

The default local setup hides it, as the configured server is the default address there.

## Acceptance criteria

- [x] No request to the server (REST, SSE, either WebSocket) leaves before the client host's config has been read; the
      header's first `needs-you` and `notifications` go to the configured server.
- [x] Nothing is ever sent to the built-in default address when the config names another server (a config that fails
      to load keeps today's fallback to the default, as `configService.init()` documents).
- [x] The bell shows the notifications at load, without waiting for its 15 s poll.
- [x] A Playwright test with `/api/config` naming another server records no request to `localhost:57087` and fails
      before the fix; the suite passes.

## Out of scope

- The server-selector's stored overrides (they win over the host config as before).
- Changing the built-in default address.

## Human test plan

N/A — fully covered by automated tests: which address a request goes to is recorded exactly by the Playwright test,
and the console errors it removes are its symptom.

## Implementation plan

Only the shell renders before the config is read: the router, the auth session and every view start after
`configService.init()` in `app-shell-init.ts`, and the stores make their clients when they first refresh. So the fix is
to define `<kobold-lair-shell>` after the config, not to change how each client finds the server (Birko's `ApiClient`
fixes its base URL when it is made).

1. `app-shell.ts`: no `define` at import; `defineShell()` defines it (once). `app-shell-init.ts` calls it right after
   `await configService.init()`. Until then `<kobold-lair-shell>` is an unknown element: nothing renders and nothing
   fetches; the wait is one local request to the client host.
2. Playwright `config-first.spec.ts`: `/api/config` names another server; no request goes to `localhost:57087`, the
   header's first `needs-you` and `notifications` go to the configured server, and the bell shows a stubbed
   notification at load. Run it on the old client to see it fail; then the whole suite.
3. CLAUDE.md: one line on the start-up order (the shell after the config).
