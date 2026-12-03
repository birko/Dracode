---
id: TASK-250
parent: null
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-03
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-249]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# A Stop button for a running Dragon reply — grill first

## Context

Found at TASK-079's close (2026-12-03). The chain for cancelling a Dragon reply now exists: TASK-079 made the tools
and the council delegation honour the token, and TASK-249 gives a reply its token. A person still cannot stop a reply
they no longer want, such as a long council delegation that went the wrong way.

This **reverses a recorded decision**: TASK-187 settled that "the cancel command drops only requests not yet started (a
running one cannot be stopped)". So it needs its own decisions before any building.

## Acceptance criteria

- [ ] Grill the open questions before building:
  - What the conversation keeps from a stopped turn: nothing; the person's message and a "stopped" note; or the
    partial reply.
  - How the turn's receipt reports changes the tools already made before the stop.
  - Whether a council member's partial work is mentioned.
  - Whether a stop is possible while a tool is mid-write. TASK-079's rule is that writes are not cut halfway.
  - What the dock shows: a Stop button, a stopped state, and what queued messages do.
  - Whether Warden's or a REST route also offers it.
- [ ] Built as the grill decides, with TASK-187's decision record updated to say what changed and why

## Out of scope

- Cancellation on shutdown, session end and a time budget (TASK-249)

## Human test plan

- [ ] Start a council delegation from the dock, press Stop: the reply ends at once, the conversation and receipt say
      what the grill decided, and the next message is answered normally
