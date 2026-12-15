---
id: TASK-283
parent: STORY-059
feature: null
status: todo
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

- [ ] Auto-advance completes a step only when each of its files was written during this run of the step (after its
      `StartedAt`) and is not empty
- [ ] `update_plan_step completed` on a step that names files is refused when a named file is missing or empty, and
      the reply says which
- [ ] A reopened task whose files exist does not have its open steps completed by a read-only turn (regression test)
- [ ] `write_file` with no content is an error, not an empty file (Birko.AI)

## Out of scope

- Steps with no files: only the model completes those (TASK-272 stands)
- `expected_content` checks beyond what the validators do today

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-283` — leave empty until then._
