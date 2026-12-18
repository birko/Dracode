---
id: TASK-303
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-34, CR-35]
pr: null
github-issue: null
jira-key: null
---

# In parallel mode a batch's reflections and escalations are not saved, and a plan may never complete

## Context

Parallel step execution is off by default.

- **CR-34, confirmed.** `KoboldPlanService.SaveBatchCopyAsync` (about 326-349) merges a batch's steps, log and
  status into the stored plan, not its `Reflections` or `Escalations`: a batch's escalation is never on the plan.
- **CR-35, plausible.** The run hooks and `update_plan_step` advance on the plan-wide `CurrentStepIndex`
  (`Kobold.cs:1431`, `UpdatePlanStepTool.cs` about 236), so a batch never stops through the hook, and only a copy
  that sees every step marks the plan Completed: a last group of two batches may never reach Done. Batches also
  share one worktree, with `edit_file` not atomic and commands running side by side. Reproduce first.

## Acceptance criteria

- [x] A batch's reflections and escalations are merged into the stored plan
- [x] CR-35 is reproduced or shown not to happen; if real, a plan whose last group has several batches completes
- [x] Tests for both

## Out of scope

- Turning parallel mode on by default

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `KoboldPlanService.SaveBatchCopyAsync` merges a batch copy's `Reflections` (by step, iteration and time) and
   `Escalations` (by id) that the stored plan lacks, and marks the stored plan Completed once every one of its steps has
   succeeded (`RunOutcomePolicy.Succeeded`): no single batch copy ever sees every step done.
2. `Drake.ExecuteTaskParallelAsync`: after its last group, a task whose stored plan completed is finished through the
   path orphan recovery uses (`CompleteOrphanedTaskAsync`: verification, acceptance, Done through the WAL, handoff note,
   commit). It used to be left Working with no Kobold, for orphan recovery to rerun it as an unfinished run.
3. Tests: two batch copies loaded before either saved, each finishing its step with a reflection and an escalation: the
   stored plan holds both of each and is Completed; a parallel run whose batches finish every step leaves the task Done.

## Outcome

**The fix.**
- **CR-34.** A parallel batch saves its copy of the plan by merging it into the stored plan (TASK-171); the merge took
  its steps, log, assignments and a failure, never its reflections or escalations, so a batch's escalation was never on
  the plan. `KoboldPlanService.SaveBatchCopyAsync` now adds the reflections (by step, iteration and time) and
  escalations (by id) the stored plan lacks.
- **CR-35, reproduced (in the code and by test).** Each batch's copy is loaded before its siblings finish, so no copy
  ever saw every step done: no batch marked the plan Completed, and the parallel branch left the task Working with no
  Kobold. Orphan recovery then reran it as an unfinished run (an automatic attempt and a whole run with nothing to do)
  before that run found the plan done. Now the merge marks the stored plan Completed once every step succeeded, and
  `Drake.ExecuteTaskParallelAsync`, after its last group, finishes a task whose plan completed through the path orphan
  recovery uses (`CompleteOrphanedTaskAsync`: verification, acceptance, Done through the WAL, handoff note, commit). A
  parked or stopped run returns before that check, as before.

**Step 6, the mutation proof** (`ParallelBatchMergeTests`, 3 tests), every mutation restored after:
- Reflections not merged: 2/3 failed — `Two_batches_saved_one_after_the_other_keep_both_reflections_and_escalations_and_complete_the_plan`,
  `A_batch_saved_twice_adds_its_reflection_and_escalation_once`.
- Escalations not merged: 3/3.
- The stored plan never marked Completed: 2/3 — the two-batches test and `A_parallel_run_whose_batches_finish_every_step_leaves_its_task_done`.
- Drake not finishing the task: 1/3 — the parallel-run test.
- Escalations merged without de-duplication: 1/3 — the saved-twice test.
- Every test failed under at least one mutation: no pure pin. `ParallelQuestionTests` (TASK-171) green.

**Judgement calls.**
- The finish reuses the orphan-recovery path rather than a new one: it is exactly "a plan completed with no live Kobold
  to end the run", and it carries the verification, acceptance and commit a run's end does.
- The parallel-run test drives Drake's real group loop with its test batch runner (`StepBatchRunner`), which saves real
  batch copies through the plan service; the batch Kobold itself is not run.

**Flagged, not fixed.** The open-steps nudge (TASK-288) reads the whole plan, so in parallel mode it can send a batch to
a sibling's step → TASK-325.

## Progress log

- step 2 — picked (the user chose it over TASK-319, 2026-12-18); ranked first on severity: a batch's escalation is never kept on the plan (silent loss), though parallel mode is off by default
- step 3 — verified: CR-34 held (`SaveBatchCopyAsync` merges steps, log, assignments and failure, not reflections or escalations). CR-35 reproduced in the code: each batch's copy is loaded before its siblings finish, so no copy sees every step done, no batch marks the plan Completed, and the parallel branch leaves the task Working with no Kobold; orphan recovery then reruns it as an unfinished run (an automatic attempt and a full run) before it is Done. Also found: the open-steps nudge (TASK-288) reads the whole plan, so it can send a batch to a sibling's step → spawned, not widened here
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (several files, three criteria)
- step 4 — layer: local
- step 5 — fix in Services/KoboldPlanService.cs, Orchestrators/Drake.cs; tests in DraCode.KoboldLair.Tests/Services/ParallelBatchMergeTests.cs; 3/3 targeted green, ParallelQuestionTests green; spawned TASK-325
- step 6 — mutations: no reflections 2/3; no escalations 3/3; never completed 2/3; Drake does not finish 1/3; escalations not deduped 1/3; fix-dependent = all three; contract pins = none; full suite 1655/1655
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
