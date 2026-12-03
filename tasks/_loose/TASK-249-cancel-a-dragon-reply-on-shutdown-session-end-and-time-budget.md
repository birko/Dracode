---
id: TASK-249
parent: null
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-03
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-079]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Cancel a Dragon reply when the server stops, its session ends, or it runs past a time budget

## Context

Found at TASK-079's close (2026-12-03). TASK-079 made the tools, and the council delegation chain, honour their
cancellation token. But a Dragon reply is started without one (`DragonRequestQueue` calls
`request.Dragon.ContinueSessionAsync(request.Message)`), so in practice nothing can cancel it:
- A server shutdown waits out a running reply. A council delegation can mean many model calls.
- A session cleaned up after 10 minutes of inactivity leaves its running reply going, with nobody listening.
- A runaway council loop has no limit.

None of this changes what a person sees in a normal reply. Stopping a reply on request is TASK-250, which needs its
own decisions.

## Acceptance criteria

- [ ] A Dragon reply runs with a token that is cancelled when the host stops, when its session is cleaned up, or when it
      runs past `KoboldLair:Dragon:ReplyTimeoutMinutes` (default 10; 0 = no limit)
- [ ] The token reaches Dragon's run (`ContinueSessionAsync` or its Birko equivalent), and through it the tools and the
      council delegation (TASK-079's chain)
- [ ] A reply stopped by the time budget ends the request with `dragon_status` `error` and a plain message saying it ran
      past its time; one stopped by shutdown or cleanup sends nothing to a socket that is gone
- [ ] The request queue moves on to the next message after a cancelled reply (TASK-187's order kept)
- [ ] Tests: each of the three causes cancels a running reply whose model call hangs, and the queue goes on

## Out of scope

- A Stop button a person presses (TASK-250)
- Giving tokens to the services the tools call (TASK-079's notes: short writes, deliberately not cancelled)

## Human test plan

- [ ] With a provider that answers slowly, start a council delegation and stop the server: it stops within its
      shutdown budget instead of waiting the reply out
