---
id: TASK-234
parent: STORY-042
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-048]
pr: null
github-issue: null
jira-key: null
---

# Dragon reports work that did not happen, and misquotes what its council returned

## Context

Found 2026-11-28 in TASK-226's human test, on the live model (throwaway server):

- Asked to have Sage add one line to a specification, Dragon answered "Done — edited blind… the write succeeded and
  the spec now carries the line." The server log shows that turn made **no** delegation and no tool call. The file was
  unchanged. Asked again, explicitly to delegate, it did the edit.
- Asked for the specification's history after a restart, Dragon showed a table of six events, one of them with a
  timestamp an hour in the future. The history tool, run on the same database, returned seven events with the right
  times.

A person who trusts the first answer believes their specification changed when it did not. One who trusts the second
reads a false history.

## Acceptance criteria

- [x] Dragon never says a change was made unless a council member's reply in that turn says it was made; a reply
      that claims a change with no tool call in the turn is caught (a test with a scripted model pins it)
- [x] What a council member returned (tables, lists, counts) reaches the person as returned, not retold. For
      example, the history tool's table is passed through, or Dragon is told to quote it
- [x] The prompts follow CLAUDE.md § Agent System Prompt Conventions

## Out of scope

- Other agents' honesty (Kobolds, Wyvern); their work is checked by the verify gate (FEATURE-078)

## Human test plan

- [x] On a throwaway server with the live model, ask Dragon for a one-line specification change and for a history:
      the change is made or Dragon says it was not; the history matches the tool's output

## Implementation plan

Decided by the person (2026-11-29): a receipt under each reply, written by code from the tools that ran; the read
tools' output attached under the reply.

1. `TurnLedger` (`Services/TurnReceipt.cs`): Birko agent hooks (`OnToolCallFinishedAsync`, full input and result) on
   Dragon, Sage, Seeker, Sentinel and Warden record every tool call; `DragonRequest.OnStarted` starts a new turn.
2. `TurnReceipt.Build`: each tool (and, for mixed tools, each action) is a change, a read or neither. A change is listed
   with who made it and its target ("Sage: manage_specification update (shop)"), apart from one that failed; a read's
   output is kept (cut at 12,000 characters); `Summary` is "Nothing was changed." or the changes and failures. A tool
   nobody classified counts as a change; a test asserts every tool of Dragon and its council is classified.
3. `dragon_message` carries `receipt` { summary, changes, failed } and `sources` [{ agent, tool, output, truncated }]
   (`DragonReceiptPayload`), as sent, saved and replayed.
4. The dock (`receiptHtml`) shows the summary under the reply and each source folded ("From Sage:
   view_specification_history"), escaped, as plain text.
5. Dragon's prompt, rule 8: say only what happened; summarise the attached outputs rather than retyping them.

## Notes

- The receipt does not rewrite Dragon's prose: a reply that claims a change in a turn that made none still reads so,
  with "Nothing was changed." under it, which the person sees. That was the decided trade-off (no model call per
  reply).
- Tests: `TurnReceiptTests` (classification, failures, cut output, every council tool classified),
  `DragonRequestQueueTests` (a scripted Dragon that claims "Done" with no tool call gets "Nothing was changed."; the
  next turn has only its own tools), e2e `dragon-dock.spec.ts` (receipt line, folded source, escaped markup).
  e2e 201 passed. .NET 859 passed, 1 failed: `StatsEndpointsTests.The_overview_counts…` expects last month's
  last-day usage in the 30-day window on the 29th; it fails on main too (verified in a worktree), a date-dependent
  defect not touched here.
- Human test (the TASK-214 throwaway server, live model): asked to pause and add a line through Sage, the reply read
  "Changed: Warden: pause_project (diner-orders); Sage: manage_specification update (diner-orders)." and the line was in
  the file; asked for the history, "Nothing was changed." with Sage's `view_specification_history` output attached,
  and Dragon's table matched it.
