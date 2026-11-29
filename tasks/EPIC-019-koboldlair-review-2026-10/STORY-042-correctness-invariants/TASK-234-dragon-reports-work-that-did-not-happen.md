---
id: TASK-234
parent: STORY-042
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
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

- [ ] Dragon never says a change was made unless a council member's reply in that turn says it was made; a reply
      that claims a change with no tool call in the turn is caught (a test with a scripted model pins it)
- [ ] What a council member returned (tables, lists, counts) reaches the person as returned, not retold. For
      example, the history tool's table is passed through, or Dragon is told to quote it
- [ ] The prompts follow CLAUDE.md § Agent System Prompt Conventions

## Out of scope

- Other agents' honesty (Kobolds, Wyvern); their work is checked by the verify gate (FEATURE-078)

## Human test plan

- [ ] On a throwaway server with the live model, ask Dragon for a one-line specification change and for a history:
      the change is made or Dragon says it was not; the history matches the tool's output

## Implementation plan

_Populated by `/tasks plan TASK-234` — leave empty until then._
