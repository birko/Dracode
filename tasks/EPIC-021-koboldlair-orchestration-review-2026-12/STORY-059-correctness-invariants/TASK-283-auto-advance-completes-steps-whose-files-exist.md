---
id: TASK-283
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-5]
pr: null
github-issue: null
jira-key: null
---

# A plan step is completed when its files merely exist, so a reopened task's steps finish without work

## Context

After a tool turn in which the model did not call `update_plan_step`, `Kobold.RunHooks.cs:170-222`
(`AutoAdvanceIfValidatedAsync`) completes the current step when `ValidateStepCompletionAsync` passes. Birko's
`FileCreationValidator` (`Birko.AI.Orchestration/Validation/StepValidators.cs`, about line 15) checks only that the
file exists. On a reopened or resumed task the files are already there, so one `list_files` completes a step, and
each later turn the next one.

Two things make it worse: `update_plan_step` itself completes a step with no check (`UpdatePlanStepTool.cs`, about
line 191; the end-of-run validation at `Kobold.cs:1103` only logs), and `write_file` without `content` writes an
empty file and returns OK (`Birko.AI/Tools/WriteFileTool.cs`, about line 27), which passes too.

## Acceptance criteria

- [x] Auto-advance completes a step only when each of its files was written during this run of the step (after its
      `StartedAt`) and is not empty
- [x] `update_plan_step completed` on a step that names files is refused when a named file is missing or empty, and
      the reply says which
- [x] A reopened task whose files exist does not have its open steps completed by a read-only turn (regression test)

Rescoped 2026-12-17 (fix-next step 3): the `write_file` criterion is Birko.AI's, upstream of this repo; it moved to
TASK-318. The non-empty checks here already keep an empty file from completing a step.

## Out of scope

- `write_file` in Birko.AI (TASK-318)

- Steps with no files: only the model completes those (TASK-272 stands)
- `expected_content` checks beyond what the validators do today

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `StepFileEvidence.Problems(step, workingDirectory, writtenThisRun)`: for each file the step names (create and
   modify), missing → "does not exist", empty → "is empty", and with `writtenThisRun` a file last written before the
   step's `StartedAt` → "was not written during this step".
2. `Kobold.RunHooks.AutoAdvanceIfValidatedAsync`: completes the step only when the validators pass and
   `Problems(..., writtenThisRun: true)` is empty.
3. `UpdatePlanStepTool`: `completed` on a step naming files is refused with the problems (`writtenThisRun: false`, so a
   step finished in an earlier run can still be marked), and the step stays as it was.
4. Tests: auto-advance on a reopened task with old files, with an empty file, and with a file written this run; the
   tool's refusal for missing and empty files.

## Outcome

**What was broken.** A plan step naming files was completed when its files merely existed: auto-advance completed the
current step after any tool turn in which Birko's validators passed, and those only ask that a file to create exists. On
a reopened or resumed task the files are already there, so one read-only turn completed a step and each later turn the
next, reporting work as done that nobody did. `update_plan_step completed` had no check at all. Now `StepFileEvidence`
requires, for auto-advance, every named file written during the step and not empty (a step never started, such as a
revised plan's new step, has no evidence), and `update_plan_step completed` is refused while a named file is missing or
empty, its reply naming the file. A step with no files is still the model's to complete (TASK-272).

**Proof the guard can fail (step 6).** With `StepFileEvidence.Problems` returning nothing, 5 of 8 `StepFileEvidenceTests`
failed. Fix-dependent: `A_reopened_task_whose_files_exist_has_no_step_completed_by_read_only_turns`,
`A_file_written_empty_during_the_step_does_not_complete_it`, `A_step_never_started_cannot_show_its_files_were_written_for_it`,
`Completing_a_step_whose_file_is_missing_is_refused_naming_it`, `Completing_a_step_whose_file_is_empty_is_refused_naming_it`.
Contract pins, not evidence: `A_file_written_with_content_during_the_step_still_completes_it`,
`Completing_a_step_whose_files_hold_something_is_accepted_even_from_an_earlier_run`,
`A_step_with_no_files_is_completed_on_the_models_word`. The existing
`A_note_queued_during_a_run…` test also caught the unstarted-step gap during the work. Full suite 1570/1570.

**Judgement calls.**
- The model's own `completed` checks presence and content, not the write time: a step finished in an earlier run (a
  resumed task) may be marked now. Requiring this run's write would have made the model redo finished work.
- Write times get 2 s of slack (`ClockSlack`): the file system stamps them from a coarse clock tick, so a file written
  just after a step starts can read as before it. A reopened task's files are minutes or days older.
- Fixtures that complete steps naming files nobody writes now write those files dated an hour back (KoboldRunHooksTests,
  PlanCoherenceTests): the files exist, so the model's word is accepted, and the old date keeps auto-advance off, as
  the tests intended.
- The `write_file` criterion is Birko.AI's, upstream: rescoped to TASK-318, blocked on the Birko fix, rather than
  changing another repository from this run or shadowing the tool here.

**Flagged, not fixed.** Birko's `FileModificationValidator` compares write times with no slack, so a file modified in
the same clock tick as its step's start fails validation; harmless in real runs (seconds apart), seen only in a test.
It is upstream and has no effect on correctness, only on a test's choice of fixture → noted on TASK-318.

## Progress log

- step 2 — picked; ranked above TASK-289 because a step reported done with no work behind it is a silent wrong result reachable on every reopened or resumed task, while the stuck sweep crossing projects needs two projects stuck at once

- step 3 — verified: rescoped: auto-advance and update_plan_step hold as written; the write_file criterion is Birko.AI's, moved to TASK-318 (blocked on the upstream fix)
- step 3b — planned in place (--no-grill): several files, 3 criteria
- step 4 — layer: local (the step checks); upstream: Birko.AI write_file → TASK-318
- step 5 — fix in Services/StepFileEvidence.cs (new), Kobold.RunHooks.cs, UpdatePlanStepTool.cs; tests in StepFileEvidenceTests.cs (fixtures: KoboldRunHooksTests, PlanCoherenceTests); suite 1570/1570 green
- step 6 — check switched off: 5/8 failed; fix-dependent = 5 named in Outcome; contract pins = 3 named in Outcome
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
