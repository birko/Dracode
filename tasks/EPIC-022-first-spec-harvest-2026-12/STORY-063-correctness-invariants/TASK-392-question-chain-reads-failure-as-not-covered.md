---
id: TASK-392
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-95, SH-92]
pr: null
github-issue: null
jira-key: null
---

# A failed answer is read as "the specification does not cover this"

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-95 (P2).** When Dragon's model call fails, the person is still told the specification does not cover the question.
  - Where: `DraCode.KoboldLair/Services/QuestionChain.cs:107`
  - When: Dragon's model call fails, or its answer is dropped for an inexact quote, on a question the specification does cover.
  - Fix: Let a level tell 'declined' from 'could not check'; give the note, and record the definition, only when Dragon really declined.
- **SH-92 (P3).** A quote made only of dots, quotation marks or spaces passes the 'quote is in the sources' check.
  - Where: `DraCode.KoboldLair/Services/QuotedAnswerLevel.cs:59`
  - When: A level's model answers with a quote of only dots or quotation marks.
  - Fix: Drop the answer when the normalized quote is empty (or shorter than a few characters).

## Acceptance criteria

- [ ] SH-95 no longer happens
- [ ] SH-92 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-392` — leave empty until then._
