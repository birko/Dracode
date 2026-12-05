---
id: TASK-248
parent: STORY-023
feature: FEATURE-026
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-02
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-143, TASK-008, TASK-253]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Switch on public previews at the godzilla release

## Context

TASK-143 builds the publishing side of previews (FEATURE-026 D23, grilled 2026-12-02). It stays off until a server has
somewhere to show previews. This task switches previews on when KoboldLair is released on godzilla, which needs
KoboldLair to run there first (TASK-008 brings the Docker image).

The decisions this follows are in TASK-143 § Implementation plan:
- static files only;
- a dedicated preview domain, separate from KoboldLair's, with one subdomain per preview;
- KoboldLair writes `KoboldLair:Previews:Path/<name>/`, and a separate static web server serves it.

## Acceptance criteria

- [ ] A preview domain is chosen (one KoboldLair's own domain is not under), with a wildcard DNS record
      (`*.<preview domain>`) through the Cloudflare Tunnel, and a certificate covering the subdomains
- [ ] A static web server runs in its own container on godzilla. It serves `<name>.<preview domain>` from
      `<Previews:Path>/<name>/`, and runs nothing it serves.
- [ ] It sends `X-Content-Type-Options: nosniff` and `Referrer-Policy: no-referrer` with every response, and no wider
      CORS or permissions than a plain static site
- [ ] An unknown subdomain answers 404, and there is no listing of the previews folder
- [ ] KoboldLair's `Previews:Path` and the preview domain are set on godzilla, and the workspace offers Publish
- [ ] godzilla's runbook records the preview domain, the container and the shared folder

## Out of scope

- The publishing side (TASK-143)
- Running apps or backends as previews (deferred, FEATURE-026 D23)

## Human test plan

- [ ] Publish a finished sample project and open its subdomain from another machine, with no account
- [ ] Unpublish it: the subdomain answers 404
- [ ] Two previews cannot read each other's storage, and neither can reach KoboldLair's sign-in

## Implementation plan

_Populated by `/tasks plan TASK-248` — leave empty until then._
