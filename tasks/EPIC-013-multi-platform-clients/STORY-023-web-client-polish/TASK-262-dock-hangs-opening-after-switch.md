---
id: TASK-262
parent: STORY-023
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-07
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# The dock never hangs on "Opening this project's conversation…"

## Context

Found 2026-12-07 in the live test of TASK-255.

1. A decision card was answered in the dock while Dragon was still answering. The dock showed "Sending your answer…
   it is taken once Dragon finishes what it is writing".
2. The person then opened another project.
3. The dock stayed on "Opening this project's conversation…" with the input disabled, and the other project's open
   card never showed.

Only a page reload recovered it. The answer did reach the server in the end.

**Cause (2026-12-08): the server.** `DragonService` awaited `answer_decision` inside the session's receive loop. The
answer was "Ask for another proposal" (TASK-255), which waits for the planner: about a minute under rate limits. Every
later message of the session, `select_project` included, waited behind it.

## Acceptance criteria

- [x] Reproduce it: a slow answer, then a project switch (`DragonDecisionSocketTests`, through the real socket; it
      fails with the old inline `await`)
- [x] The project opens while the answer is worked out, and the answer still gets its reply when done. If it fails,
      the reply says so (`Failed`), and the card stays to answer again
- [x] No uncaught exception in the console meanwhile (TASK-256's guards)

## Out of scope

- TASK-256 (the socket closing when Dragon cannot start)

## Human test plan

- [x] Answer a card while Dragon is still replying, switch projects at once: the new project's conversation and cards
      appear

## Implementation plan

1. `DragonService`: `answer_decision` runs `AnswerDecisionInBackgroundAsync` without awaiting it. Its reply
   (`decision_answer_result`) is sent when done, and a failure is logged and replied as `Failed`. Concurrent sends on
   one socket are serialized by .NET (`WebSocketSend`).
2. `Program.cs` takes a `DecisionDesk` registered in DI when there is one, so a test can slow an answer down.
3. Client: a `Failed` result keeps the card with its reason, as `InvalidAnswer` does.

## Notes

- 2026-12-08: the socket test (+1) fails with the inline `await` put back.
- The human test was the live run where it was seen. The test reproduces it with a desk whose answer waits on a gate.
