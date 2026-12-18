---
id: TASK-325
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

# In parallel mode the open-steps nudge can send a batch to work on another batch's step

## Context

Found while fixing TASK-303 (2026-12-18), read in the code, **not measured**. Parallel step execution is off by default.

When a plan run's model ends its turn with steps open, it is told once which steps are open
(`Kobold.OpenStepsNudge`, TASK-288): "Step N (…) is still open … Call a tool to work on step N now". The nudge reads the
whole plan (`RunOutcomePolicy.FromPlan(plan)` and `plan.Steps`). A parallel batch's copy holds every step, its siblings'
included, and those read Pending in it (the copy was loaded before the siblings ran). So a batch that finished its own
steps is told to work on a sibling's step, and may redo work another Kobold is doing in the same worktree at the same time.

The batch's run verdict reads the whole plan the same way, so a batch that finished its own steps ends "unfinished"
(Working) rather than Done; Drake's parallel path does not read a batch's verdict except for a failure, so that part has
no effect today.

## Acceptance criteria

- [x] A parallel batch's open-steps nudge names only its own assigned steps, and none when those are done
- [x] A test with a batch copy whose own steps are done and a sibling's step open: no nudge
- [x] Whether a batch's verdict should read only its own steps is decided and recorded (and changed if so)

## Out of scope

- Merging a batch's reflections and escalations, and completing the plan after the last group (TASK-303)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `Kobold.OpenStepsNudge` reads a batch copy's own steps (`KoboldImplementationPlan.BatchSteps`) rather than the
   whole plan: it names only those, none when they are done, and none when one of them failed (the verdict settles it).
   A plan with no batch reads as before.
2. The batch verdict stays on the whole plan (decided, criterion 3): a batch Kobold reading Done would look like the
   task's end to anything that reads a Kobold's status, while Drake decides the task from the merged plan (TASK-303).
3. Tests (unit, on `OpenStepsNudge`): a batch whose own step is done and a sibling's open gets no nudge; a batch whose own
   step is open is named its step, not the sibling's; a batch whose own step failed gets none; a plan with no batch is
   unchanged.

## Outcome

**The fix.** A plan run whose model ends its turn with steps open is told once which steps are open (TASK-288). The
message read the whole plan, and a parallel batch's copy holds its siblings' steps as Pending, so a batch whose own steps
were done was told to work on a sibling's step, beside the Kobold doing it. `Kobold.OpenStepsNudge` now reads a batch
copy's own steps (`BatchSteps`): it names only those, none when they are done, and none when one of them failed. A plan
with no batch reads as before (the same checks `RunOutcomePolicy.FromPlan` makes).

**Criterion 3, decided: a batch's verdict stays on the whole plan.** A batch Kobold whose own steps are done ends
"unfinished" (Working), not Done. Reading Done, it would look like the task's end to anything that reads a Kobold's
status, while the task is not done until every batch is; Drake decides the task from the merged plan after the last
group (TASK-303) and reads a batch only for a failure.

**Step 6, the mutation proof** (`BatchNudgeTests`, 4 tests), every mutation restored after:
- The batch ignored (whole plan read): 2/4 failed — `A_batch_whose_own_step_is_done_is_not_sent_to_a_siblings_step`,
  `A_batch_whose_own_step_is_open_is_told_that_step_only`.
- Its own failed step not checked: first survived (a one-step batch's failed step is not open, so no nudge either way);
  the test now gives the batch a failed and an open step, then 1/4 — `A_batch_with_a_failed_step_of_its_own_is_not_nudged_to_its_open_one`.
- `A_plan_with_no_batch_is_read_whole_as_before`: a **contract pin, not evidence**.

**Judgement calls.** Unit tests on `OpenStepsNudge` rather than a batch run: the nudge is the whole change. TASK-303's parallel-run
test stubs the batch Kobolds, so no test runs a batch Kobold through its nudge.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked; the remaining defect in STORY-059 that lands on a person's work (TASK-317 is not reached in practice, TASK-323 is a flaky test, TASK-324 is coverage)
- step 3 — verified: held. `OpenStepsNudge` reads `RunOutcomePolicy.FromPlan(plan)` and `plan.Steps`; a batch's copy holds its siblings' steps as Pending, so a batch whose own steps are done is sent to a sibling's
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (three criteria)
- step 4 — layer: local
- step 5 — fix in Models/Agents/Kobold.cs; tests in DraCode.KoboldLair.Tests/Agents/BatchNudgeTests.cs; 4/4 targeted green, AttemptBudgetTests and KoboldRunVerdictTests green
- step 6 — mutations: batch ignored 2/4; own failure not checked survived, test tightened, then 1/4; fix-dependent = the three batch tests; contract pins = the no-batch test; full suite 1667/1667
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
