---
id: TASK-323
parent: STORY-059
feature: null
status: done
picked-by: fix-next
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

- [x] The test waits for the write by an event or a generous timeout (not a fixed 2 s window), and still fails when
      the queue never writes the revision (prove it with the queue's TASK-267 fix reverted)
- [x] Other tests in the file that poll with a short fixed window are checked and treated the same

## Out of scope

- The plan save queue's own behaviour (TASK-267)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-323` — leave empty until then._

## Outcome

**The fix.** `ReopenedPlanTests.A_debounced_save_after_a_flush_is_still_written` gave the debounced write 2 seconds
(40 × 50 ms), which a full parallel suite once exceeded (6 s), and the test then reported a lost write that had not
happened. It now waits through `EventuallyAsync`, which polls every 50 ms up to a 30-second deadline. The file's other
short window, in `Once_written_a_plan_is_read_back_from_the_store_not_shared_from_memory`, uses it too and now asserts the
write landed (it used to go on silently after 2 s).

**Step 6:** with TASK-267's queue retirement undone (`FlushPlanAsync` leaving the flushed queue in place, so the
revision after it is never written), `A_debounced_save_after_a_flush_is_still_written` still fails, after its 30 s
deadline; 11/12 of the file pass. Restored after.

**Judgement calls.** A deadline rather than an event: the queue has no completion signal a test could wait on, and adding
one to production code for a test is more than this needs. A failing run now takes 30 s instead of 2 s; a passing one is
as fast as before.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked (the user asked for 317, 323 and 326, 2026-12-18)
- step 3 — verified: held. `A_debounced_save_after_a_flush_is_still_written` polls 40 × 50 ms (2 s) for the write; it failed once under a full-suite run (6 s) and passed 3/3 alone. `Once_written_a_plan_is_read_back_from_the_store_not_shared_from_memory` waits the same 2 s, but does not assert the write happened, so a slow write there would only weaken it
- step 3b — not planned: one file, two criteria, no feature:, no unknowns
- step 4 — layer: local (the test)
- step 5 — fix in DraCode.KoboldLair.Tests/Services/ReopenedPlanTests.cs (EventuallyAsync, both short windows); 12/12 green
- step 6 — TASK-267's queue retirement undone: A_debounced_save_after_a_flush_is_still_written failed (after 30 s), 1/12; restored; full suite 1673/1673 (against Birko a766336e)
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
