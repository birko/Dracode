---
id: TASK-107
parent: STORY-016
feature: FEATURE-018
status: done
priority: P3
assignee: human
created: 2026-10-07
depends-on: [TASK-045, TASK-138]
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Verify the run events stream survives behind nginx

## Context

Split from TASK-045's human test plan on 2026-10-07: the SSE endpoint works directly (verified live with `curl -N`), and
the proxy settings are documented in `docs/setup-guides/RUN_EVENTS_SSE.md`, but nginx is not installed on the machine
that closed TASK-045, so the stream was never run through a proxy.

## Acceptance criteria

- [x] With the documented nginx `location` block, a run's stream reaches the client frame by frame (not buffered until the end)
- [x] A run that is quiet for longer than nginx's default 60 s read timeout keeps its stream open
- [x] The guide is corrected if anything in it was wrong

## Out of scope

- Other proxies (IIS, Caddy, Traefik)

## Human test plan

- [x] Run KoboldLair.Server behind nginx with the guide's settings; `curl -N` a run's events through nginx and watch frames arrive as they happen
- [x] Start a run that pauses over 60 s between events; the stream stays open (heartbeats arrive) until the run ends

## Implementation plan

1. A throwaway Testing server (LAN vLLM model, JWT) on :57214, and nginx 1.27-alpine in Docker in front of it
   (`upstream koboldlair { server host.docker.internal:57214; }`), with the guide's `location` block verbatim plus a
   `location /` for everything else.
2. An ad-hoc run told to call `run_command` with `sleep 75`, its stream read through nginx with `curl -N` and a timestamp
   on every line.
3. The same with the corrected block and `proxy_read_timeout` removed (nginx's default 60 s), the run started through
   nginx too.

## Notes

- **Frame by frame:** each frame came through nginx the moment it happened (the tool call at 18:45:04, its result at
  18:46:19, `kobold_complete` at 18:46:20, then the stream closed). Nothing was held back.
- **Quiet over 60 s:** 75 s with no event, a `: heartbeat` every 15 s, the stream open throughout. Also with nginx's
  default `proxy_read_timeout` (60 s): the heartbeat resets it (18:46:38 to 18:47:53, five heartbeats).
- **Guide corrected:** with `location /api/v1/runs/` (trailing slash) and `proxy_pass`, nginx answers `/api/v1/runs`
  itself with a 301, so listing runs and `POST /api/v1/runs` (starting one) broke behind the documented block (checked:
  301 through it; 200 / 400-from-the-server with the fix). `docs/setup-guides/RUN_EVENTS_SSE.md` now uses
  `location /api/v1/runs` and says why, and records the default-timeout result.
- Seq 1 (`kobold_run_started`) was published before the stream connected, as expected: no replay.
- Windows reserves 57101–57200 on this machine (Hyper-V), so :57107 refused to bind; use :57214.
