---
id: TASK-272
parent: STORY-031
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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

- [x] A step with no files to create or modify is never completed by auto-advance; it completes only through
      `update_plan_step` (or the existing end-of-run paths), so its outcome is the model's report.
- [x] A step with files still auto-advances as before when they validate.
- [x] A regression test: a no-file step whose tool calls failed stays InProgress after the tool turn; the test fails
      on the code before the fix.

## Out of scope

- Judging a step's success from its tool results (exit codes, "Error:" replies): a larger change; this task only
  stops claiming success where nothing was checked.
- The missing working directory itself: TASK-273.
- Changing Birko's validators.

## Human test plan

- [x] A live run like TASK-028's `coherence-5` (strict sandbox, a plan whose first step is `pip install …`): the
      install step is not auto-completed; the Kobold marks it failed or skipped, and with
      `Planning:CoherenceCheck` on the check runs after it. Expected: no "AUTO-ADVANCE" line for that step.

## Implementation plan

1. `Kobold.RunHooks.cs` `AutoAdvanceIfValidatedAsync`: return before validating when the step has no
   `FilesToCreate` and no `FilesToModify`.
2. `KoboldRunHooksTests`: a no-file step whose tool call errored stays open and the run goes on; a no-file step the
   model marks completes (not auto-completed). Both fail on the code before.

## Notes

- 2026-12-14: the only auto-advance is `AutoAdvanceIfValidatedAsync` (the enhanced path); the basic path has none.
  A no-file step the model never marks now ends the run incomplete, as a file step whose files do not validate
  already did. Suite: 1428/1428.
- **Live** (2026-12-14, `coherence-6`, this build in the TASK-271 image, Linux, `strict` sandbox, pi-zai,
  `Planning:CoherenceCheck` on): step 1 "Install PyYAML via pip" stayed open through its failed calls (no
  AUTO-ADVANCE line in the whole run; before, it completed after one tool turn). The Kobold did not mark it failed:
  it tried `--break-system-packages`, a venv and the caches, stalled at 50% and escalated WrongApproach, so the
  coherence check had no failed step to read (TASK-028).
- Seen on the way: `coherence-5`, resumed under this build, re-ran every Drake cycle ending "reached iteration limit
  (6/9 steps done)" within seconds: its step 7 names `/tmp/yamlshim/yaml.py`, outside the workspace, which never
  validates (unchanged by this task). Paused.
