---
id: TASK-250
parent: null
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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

- [x] Grill the open questions before building (2026-12-05, see Implementation plan):
  - What the conversation keeps from a stopped turn: nothing; the person's message and a "stopped" note; or the
    partial reply.
  - How the turn's receipt reports changes the tools already made before the stop.
  - Whether a council member's partial work is mentioned.
  - Whether a stop is possible while a tool is mid-write. TASK-079's rule is that writes are not cut halfway.
  - What the dock shows: a Stop button, a stopped state, and what queued messages do.
  - Whether Warden's or a REST route also offers it.
- [x] Built as the grill decides, with TASK-187's decision record updated to say what changed and why

## Out of scope

- Cancellation on shutdown, session end and a time budget (TASK-249)

## Human test plan

- [x] Start a council delegation from the dock, press Stop: the reply ends at once, the conversation and receipt say
      what the grill decided, and the next message is answered normally

## Implementation plan

Grilled with the user 2026-12-05.

- **What is kept.** The person's message and Dragon's line "Stopped by you before answering." go into the saved
  history and Dragon's context, always. The model then knows what it was asked and that it was stopped, and a reload
  shows the same.
- **Receipt.** A stopped turn carries the receipt of what ran before the stop, and so does a timed-out one (TASK-249
  sent none, so changes made before the time limit were reported nowhere). A council member's tool calls are in that
  receipt; there is no separate summary.
- **Mid-write.** A stop waits for a write in progress to finish, by TASK-079's rule (a person's `specification.md` and
  the bookkeeping after a recorded change are never cut halfway). Looked up, not decided.
- **Dock.** While Dragon answers, Send becomes Stop. The turn then shows "Stopped" with its receipt, and messages
  queued behind it are answered next, as usual.
- **Elsewhere.** `/wyvern`'s `cancel_dragon_request` also stops the running reply, and gains an owner check: only the
  session's own user, or an admin. It had none, so any `/wyvern` client that knew a session id could drop that
  session's queued messages.
- **TASK-187's record** is updated: a person can now stop a running reply.

## Notes

- **Done 2026-12-06.**
- **Server.**
  - `DragonRequestQueue.StopSessionReplyAsync` marks the session's running request `StoppedByPerson` and cancels its
    token. The run's stopped path records the turn in Dragon's context (`DragonAgent.RecordStoppedTurn`), saves it
    through `OnResponse` (the history entry carries `stopped`), and sends `dragon_message { stopped: true, receipt }`
    and `dragon_status complete`. The queue then goes on.
  - `DragonRequest.BuildReceipt` (set by `DragonService` from the session's ledger) gives the stopped turn and a
    timed-out one their receipt; the timeout `error` now carries `receipt`.
  - `/dragon` takes `stop_reply` for its own session.
  - `cancel_dragon_request` now stops the running reply as well as dropping waiting ones, only when
    `DragonService.MayControlSession` allows it: an admin, or the session's owner (the local owner with sign-in off).
    Anyone else, a missing session or no caller reads as "No active request found".
  - The `/wyvern` caller travels from the endpoint through `WyrmService` to the commands (an `AsyncLocal` in
    `WebSocketCommandHandler`).
- **Dock.**
  - `b-chat`'s busy mode (Birko.Web TASK-1071, v0.5.21, asked for this task) is on while a reply is running
    (`DockState.running`): with the input empty the button reads Stop and sends `stop_reply`
    (`DragonConnection.stop`); once typing starts it is Send, so the queue works.
  - A stopped turn renders as an italic note with its receipt and sources.
  - A timed-out turn's error line ends with its receipt.
- **Records.** TASK-187's record has a "Changed since" section; CLAUDE.md's "One reply at a time" says the person can
  stop a reply.
- **Tests.**
  - `DragonStopTests` (3): stop with receipt, turn kept, queue goes on; nothing running; timeout receipt.
  - `DragonStopSocketTests` (2): over the real socket, with a model that never answers.
  - `WyvernCommandTests` (+1, and the cancel test now owner-scoped): owner and admin may, another user and no caller may
    not.
  - `dragon-stop.spec.ts` (3).
  - Mutations, 12, each killed (queue 4, socket 2, owner check 2, dock 2, timeout receipt 2).
  - .NET full suite 1064/1064; Playwright 211/211 on a throwaway client host.
- **Human test.** Run 2026-12-06 under AppHost, in Chrome, recorded as `task-250-dragon-stop.gif`.
  - "Ask Warden to list every project and give me a detailed progress report…": the button read Stop, and the status
    reached "Warden: Thinking (round 2)…".
  - Stop ended it at once with *"Stopped by you before answering."*, "Nothing was changed." and Warden's eight reads so
    far; the button went back to Send.
  - The next message was answered normally, and Dragon knew it had been stopped.
  - After a reload, the saved conversation replayed the turn the same way. No console errors.
- **Found, not fixed here.** `tsc --noEmit` reports 33 errors, all in Birko.Web's sources under DraCode's tsconfig
  (`NodeListOf` / `HTMLCollection` not iterable: no `DOM.Iterable` lib). They predate this task; the esbuild build is
  unaffected.
