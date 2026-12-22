---
id: TASK-333
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [CR-43]
pr: 256
github-issue: null
jira-key: null
---

# Kobold resume: the checkpoint load, the resume message and the shutdown save in a class of their own

## Context

Filed by TASK-311, which split `Kobold.cs` along the first two of the seams the review named (CR-43): the prompt text
went to `KoboldPromptBuilder`, `RunOutcomePolicy` already stood alone (TASK-282), and the basic plan path was deleted.
`Kobold.cs` is 1,979 lines after it. This is one of the seams left.

`Kobold.LoadResumableCheckpointAsync`, `SaveStateOnShutdownAsync` and the resume message built in `RunPlanStepsAsync`
(answers not yet delivered, unheard revision notes, the specification change note, "continue from step N") decide
what a resumed run hears. They are spread through the run path, and the message is composed inline.

## Acceptance criteria

- [x] A `PlanResume` class owns loading a resumable checkpoint, composing the resume message and the shutdown save,
      with its own tests (each resume message case, a checkpoint deleted after an LLM failure on resume)
- [x] No behaviour change: the existing suite passes

## Out of scope

- The other seams of CR-43 (each its own task)

## Human test plan

N/A — fully covered by automated tests.
## Outcome

How a plan run picks up where an earlier one stopped now lives in its own class, `PlanResume`
(`Models/Agents/PlanResume.cs`).
- **What it covers:** which checkpoint a run resumes (`LoadAsync`), what the run is told on resuming (`Message`),
  what a stopped run saves (`SaveOnStopAsync`), and dropping a checkpoint whose resume failed its model call before
  any step was done (`DropIfItBrokeTheResumeAsync`).
- **What stays in `Kobold`:** `RunPlanStepsAsync` calls it, and `SaveStateOnShutdownAsync` is now a one-line call.
  The tag helpers (`HoldsTag`, `UserText`) moved with it, and `HoldsAnswer` is gone (it only called `HoldsTag`).
  `Kobold.cs` went from 2,008 to 1,917 lines. The resume message used to be composed in the middle of the run loop.
- **No behaviour change:** the code moved as it was, apart from `Message` returning the number of new answers for the log line.

**Tests.** `PlanResumeTests` has 15 cases:
- 5 for what the run is told: after a restart; an answer not yet heard, and one already heard; an answer to a
  finished plan; a revision not yet heard, and one already heard;
- 4 for which checkpoint is resumed: a plan on its first step; a plan past it; a batch with other steps; a
  checkpoint past the plan's end, which is deleted;
- 4 for dropping a checkpoint (by outcome and progress);
- 2 for what a stopped run saves (a whole-plan run; a batch that did not ask).

**Proof that the tests can fail.** Three mutations against the 56 resume tests (these 15, plus `KoboldRunHooksTests`,
`ResumedSpecificationTests` and `ReopenedPlanTests`), each reverted and checked with `cmp`:

| Mutation | Failed | Tests that failed |
|---|---|---|
| Answers already heard are sent again | 2 | `An_answer_not_yet_heard_is_delivered_with_the_pause_and_one_already_heard_is_not`, `KoboldRunHooksTests.An_answer_already_in_the_restored_conversation_is_not_delivered_again` |
| The checkpoint is dropped even after progress | 1 | `A_failed_model_call_on_resume_with_no_step_done_drops_the_checkpoint(LlmFailed, 2, false)` |
| A batch's steps are not compared | 2 | `A_batch_resumes_only_a_checkpoint_of_the_same_steps`, `KoboldRunHooksTests.In_parallel_batches_the_asker_keeps_its_log_entry_and_checkpoint_and_the_sibling_its_finished_step` |

The remaining `PlanResumeTests` cases are contract pins on the moved code: they passed before and after the move.
Suite: 1766/1766.

**Judgement call.** `PlanResume` is built over the Kobold, as `KoboldPromptBuilder` is (TASK-311), and not over a copy
of its state. That kept the move a verbatim one.

## Progress log

- step 2 — picked at the user's request (2026-12-22: "333-335 could be done now?"), first of the three; ranked above TASK-310 by that request, not by the keys (TASK-310 is P2)
- step 3 — verified: held (LoadResumableCheckpointAsync, SaveStateOnShutdownAsync and the resume message composed inline in RunPlanStepsAsync)
- step 3b — not planned: two files, 2 criteria, no feature:, no unknowns (the TASK-311 pattern)
- step 4 — layer: local
- step 5 — PlanResume.cs; Kobold.cs calls it; tests in PlanResumeTests (15); CLAUDE.md; suite 1766/1766
- step 6 — 3 mutations: 2/56, 1/56, 2/56 failed; fix-dependent = the tests named in the Outcome; contract pins = the other PlanResumeTests
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
