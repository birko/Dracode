---
id: TASK-272
parent: STORY-031
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-14
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: [TASK-028]
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-054]
pr: null
github-issue: null
jira-key: null
---

# Auto-advance completes a step that has no files to check

## Context

Found in TASK-028's live run on 2026-12-14 (project `coherence-5`, a Linux container, pi-zai, `strict` sandbox).
The plan's step 1/4 was "Install PyYAML dependency": no files to create or modify. Its two tool calls both failed:
`run_command pip install pyyaml` answered "Invalid working directory" (TASK-273) and `list_files` "Directory not
found". After that one tool turn the log said "⚠️ AUTO-ADVANCE: Step 1 validated as complete but agent didn't mark
it" and the step was Completed ("Auto-completed by validation").

Mechanism: after every tool turn in which the model did not call `update_plan_step`,
`Kobold.RunHooks.cs` `AutoAdvanceIfValidatedAsync` asks `Kobold.ValidateStepCompletionAsync`, which runs Birko's
`StepValidationService` (`Birko.AI.Orchestration/Validation/StepValidationService.cs`). Its validators check the
step's files; a step that names none raises no issue, so `Success` is true and the step completes after its first
tool turn, whatever its tool calls returned. A command step (install, run, migrate, test) is exactly that kind.

What is lost: the step's failure. `update_plan_step` is never called, so the coherence check (TASK-028), which runs
only there, never sees it; the plan shows a dependency installed that is not; later steps build on it (here, step 3
wrote `import yaml` and the Kobold spent two minutes and a stall escalation trying to get PyYAML). This is also why
TASK-028's live test cannot reach its revision branch through a failed step.

After the Kobold stalled and escalated WrongApproach, the planner revised the plan (9 steps) and the next run
auto-completed the same "Install PyYAML dependency" step again after one tool turn, at 09:24:57; the Kobold only then
reported it failed, as a transient retry, while already on a later step.

## Acceptance criteria

- [ ] A step with no files to create or modify is never completed by auto-advance; it completes only through
      `update_plan_step` (or the existing end-of-run paths), so its outcome is the model's report.
- [ ] A step with files still auto-advances as before when they validate.
- [ ] A regression test: a no-file step whose tool calls failed stays InProgress after the tool turn; the test fails
      on the code before the fix.

## Out of scope

- Judging a step's success from its tool results (exit codes, "Error:" replies): a larger change; this task only
  stops claiming success where nothing was checked.
- The missing working directory itself: TASK-273.
- Changing Birko's validators.

## Human test plan

- [ ] A live run like TASK-028's `coherence-5` (strict sandbox, a plan whose first step is `pip install …`): the
      install step is not auto-completed; the Kobold marks it failed or skipped, and with
      `Planning:CoherenceCheck` on the check runs after it. Expected: no "AUTO-ADVANCE" line for that step.

## Implementation plan

_Populated by `/tasks plan TASK-272` — leave empty until then._
