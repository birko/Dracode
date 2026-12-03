---
id: TASK-249
parent: null
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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

- [x] A Dragon reply runs with a token that is cancelled when the host stops, when its session is cleaned up, or when it
      runs past its time budget (the existing `KoboldLair:Limits:DragonRequestTimeoutSeconds`, default now 600; 0 = no limit)
- [x] The token reaches Dragon's run (`ContinueSessionAsync` or its Birko equivalent), and through it the tools and the
      council delegation (TASK-079's chain)
- [x] A reply stopped by the time budget ends the request with `dragon_status` `error` and a plain message saying it ran
      past its time; one stopped by shutdown or cleanup sends nothing to a socket that is gone
- [x] The request queue moves on to the next message after a cancelled reply (TASK-187's order kept)
- [x] Tests: each of the three causes cancels a running reply whose model call hangs, and the queue goes on

## Out of scope

- A Stop button a person presses (TASK-250)
- Giving tokens to the services the tools call (TASK-079's notes: short writes, deliberately not cancelled)

## Human test plan

- [x] With a provider that answers slowly, start a council delegation and stop the server: it stops within its
      shutdown budget instead of waiting the reply out

## Implementation plan

Decided with the user 2026-12-03:

- **The time budget** is the setting that already existed, `KoboldLair:Limits:DragonRequestTimeoutSeconds`, not a new
  `Dragon:ReplyTimeoutMinutes`. Its default rises from 300 to **600** (10 minutes), long enough for a council
  delegation on the LAN models. 0 now means no limit; before, it meant an immediate one.
- **The request's own token** (each `DragonRequest` already had a `CancellationTokenSource`) reaches
  `DragonAgent.ContinueSessionAsync`, then `ContinueAsync`, then the tools and council members (TASK-079's chain).

## Notes

- **Done 2026-12-03.**
- **Time budget:** the queue's timer already cancelled the request's token on timeout. The token reached nothing, so the
  reply ran on and the queue waited for it. Now the reply stops, the request is marked `TimedOut`, and the person gets
  `error` of type `timeout`: "Dragon's reply ran past its time limit (10 min) and was stopped. Ask again, or ask for a
  smaller step."
- **The setting had never been applied:** DragonService built its own queue without passing the configured timeout. It
  passes it now.
- **A second, idle queue:** `Program.cs` also registers a `DragonRequestQueue` in DI, which only
  `WebSocketCommandHandler` reads (for statistics, which would be empty). It's left as is; worth folding into TASK-137
  (the command router).
- **Shutdown:** `DragonRequestQueue.Dispose`, reached through DragonService's disposal, already cancelled every request,
  and shutdown never waited out a running reply (TASK-181). The difference now is that the reply actually stops: its
  model call, tools and council members end, instead of running on in the background until the process exits.
- **Session end:** `EndSessionAsync` drops a session's waiting requests and stops its running one, marked
  `SessionEnded`, so nothing is sent. DragonService's 10-minute cleanup calls it for each expired session.
- **TASK-187 kept:** a person's cancel command (`CancelSessionRequestAsync`) still drops only waiting messages. A Stop
  button is TASK-250.
- **Tests.**
  - `DragonReplyCancellationTests` (5):
    - over budget: stopped, said, and the next message answered;
    - no budget (0): a 300 ms reply is not cut;
    - shutdown: stopped and nothing sent;
    - session end: running and waiting requests stopped, another session unaffected;
    - the cancel command still leaves the running reply alone.
  - The 6 existing queue tests still pass.
  - Mutations:
    - Dragon ignoring the token fails 3 tests;
    - ending a session that leaves the running reply fails 1;
    - 0 as an immediate limit fails the no-budget test (strengthened after it first passed);
    - a timeout not being said fails 1.
  - Full suite 1014/1014.
- **Human test:** run through the automated shutdown test on the real queue and a real Dragon agent (the model call
  hangs until cancelled). No live model was needed. As noted, shutdown never waited; the reply now stops instead of
  lingering.
