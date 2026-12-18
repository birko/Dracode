---
id: TASK-323
parent: STORY-059
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# A plan-save test fails when the full suite is slow: it waits only 2 seconds for the write

## Context

Found while closing TASK-298 (2026-12-18): the full suite failed one test,
`ReopenedPlanTests.A_debounced_save_after_a_flush_is_still_written` (6 s), and it passed 3 of 3 runs on its own.
The test polls 40 times at 50 ms (`DraCode.KoboldLair.Tests/Services/ReopenedPlanTests.cs:84`), so it allows 2 s for
the debounced save to reach the store. Under a parallel full-suite run that is not always enough, and the test
reports a lost write that did not happen.

## Acceptance criteria

- [ ] The test waits for the write by an event or a generous timeout (not a fixed 2 s window), and still fails when
      the queue never writes the revision (prove it with the queue's TASK-267 fix reverted)
- [ ] Other tests in the file that poll with a short fixed window are checked and treated the same

## Out of scope

- The plan save queue's own behaviour (TASK-267)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-323` — leave empty until then._
