---
id: TASK-239
parent: STORY-055
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-01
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

# The overseer and Dragon levels answer from the features' decision ledgers too

## Context

Found at FEATURE-078's review (2026-12-01, D18, D19): the Overseer level (`OverseerLevel.SourcesAsync`) reads the
specification, `analysis.md` and the answered stored decisions, and Dragon's level the specification and the answered
decisions, but neither reads the per-feature decision ledger (D6, `Feature.Decisions` in the features sidecar, with
the person's verdicts and reasons).

Decided by the person: both levels read the features' decision ledgers as a source too, so a question the person
already settled in a feature's ledger is answered from it, with the quote checked against it.

## Acceptance criteria

- [ ] The Overseer and Dragon levels include the features' decision ledgers (decision, state, reason) in their
      sources, and an answer may quote them
- [ ] A question a ledger settles is answered at that level (a test with a scripted model pins it, red today)
- [ ] Proposed, deferred and removed decisions are given as such, never as settled to build

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [ ] On a throwaway server with the live model, a Kobold's question that a feature's approved decision settles is
      answered by the Overseer or Dragon, quoting the decision, and never reaches the person

## Implementation plan

_Populated by `/tasks plan TASK-239` — leave empty until then._
