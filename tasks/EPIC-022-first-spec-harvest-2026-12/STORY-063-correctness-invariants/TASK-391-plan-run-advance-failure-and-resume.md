---
id: TASK-391
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-78, SH-80, SH-81, SH-82]
pr: null
github-issue: null
jira-key: null
---

# How a plan run advances, fails and resumes

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-78 (P2).** Moving to the next step restarts a step that is already finished.
  - Where: `DraCode.KoboldLair/Models/Agents/Kobold.RunHooks.cs:233`
  - When: The model marks step 2 completed or skipped before step 1, then marks step 1.
  - Fix: Advance to the next Pending/InProgress step (past the end when none) in update_plan_step and the auto-advance, and never Start() a finished step.
- **SH-80 (P2).** A failed model call throws away the plan's progress, although the resume code expects the next retry to continue the step.
  - Where: `DraCode.KoboldLair/Models/Agents/Kobold.cs:1059`
  - When: A model call fails for good (rate limit, outage) after some steps of a plan are completed, and failure recovery retries the task.
  - Fix: Keep the plan InProgress when the run failed only on its model call with no failed step; mark it Failed only when RunOutcomePolicy.FromPlan says so.
- **SH-81 (P3).** The resume message says one step too many was completed.
  - Where: `DraCode.KoboldLair/Models/Agents/PlanResume.cs:81`
  - When: Any run resumed from its checkpoint after a restart or an unfinished run, with no answer or revision note waiting.
  - Fix: Say 'completed steps up to step {StepIndex}'.
- **SH-82 (P3).** A project task run without a plan ignores cancellation and never hears a person's decisions.
  - Where: `DraCode.KoboldLair/Models/Agents/Kobold.cs:701`
  - When: A project task run without a plan is cancelled, times out, meets a shutdown, or has an answered decision.
  - Needs: Planning:Enabled = false, or planning threw something other than PlanningFailedException
  - Fix: Have Drake call StartWorkingWithPlanAsync with its token in the no-plan case too, and delete StartWorkingAsync.

## Acceptance criteria

- [x] SH-78 no longer happens
- [x] SH-80 no longer happens
- [x] SH-81 no longer happens
- [x] SH-82 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

1. **SH-78.** `KoboldImplementationPlan.MoveToNextOpenStep` moves the plan on, in `update_plan_step` and in the
   auto-advance: the next open step, else an open one before it, else one that did not succeed (the model may still do it),
   else past the end. `RunHooks.StartCurrentStep` starts only an open step.
2. **SH-80.** A run that failed marks its plan failed only when `RunOutcomePolicy.FromPlan` says a step did not succeed.
   Otherwise the plan stays `InProgress`, with the reason in its log, and the retry goes on after its finished steps. The
   failed task's saved conversation is still deleted, so the retry starts from a fresh prompt over the kept plan. A run
   that threw marks its plan failed, as before.
   - Parallel runs: a step a batch left in progress was never taken up again, which the kept plan would have made common,
     so the next run now takes it. A batch's failed plan was never written to the stored one; it is now.
3. **SH-81.** The resume message names the steps the plan holds as finished, rather than a number derived from the
   checkpoint's position. With none finished it names none.
4. **SH-82.** Drake runs a task without a plan through `StartWorkingWithPlanAsync` with the run's token.
   `Kobold.StartWorkingAsync` and `Drake.StartKoboldWorkAsync` are deleted; the tests that used them use the one run.

Tests: `Services/PlanRunProgressTests.cs`, `Agents/PlanResumeTests.cs`.
