---
id: TASK-284
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-6]
pr: 213
github-issue: null
jira-key: null
---

# A planner that returns no plan, even on a failed model call, yields a one-step "Execute task" plan

## Context

`KoboldPlannerAgent.CreatePlanAsync` (`Agents/KoboldPlannerAgent.cs:174-200`) runs the planner and reads the plan
its tool captured. When there is none (the model never called `create_implementation_plan`, or the model call
failed) it builds a plan of one step, "Execute task", with no files, sets it Ready and returns it as if planned.
That plan has nothing for step validation to check, gets the smallest iteration budget (TASK-302), and hides a
provider failure behind a run that then starts anyway.

## Acceptance criteria

- [x] A failed planner model call surfaces as a failure with its classification (`LlmFailure`), not as a plan
- [x] A planner that answered without a plan is asked once more; still none fails the planning with a reason the
      task shows
- [x] No code path returns the one-step fallback plan silently; a regression test covers both cases

## Out of scope

- `RevisePlanAsync` returning null, which already goes to a person on the escalation card (TASK-269)
- Giving the planner read tools (TASK-308)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Not drafted (see the step-3b log line): the fix was written from the acceptance list.

## Outcome

The Kobold planner no longer invents a plan. A failed or unconfigured model call throws `PlanningFailedException`
carrying the provider's `LlmFailure`; an answer without a plan gets one reminder (`NoPlanReminder`, continuing the same
conversation) and then throws. Drake catches it, fails the Kobold with "Planning failed: …" and the classification
(`Kobold.FailPlanning`), skips the run, and the usual end-of-run sync writes Failed with that failure, so recovery retries
a transient cause after its backoff and Retry-After.

**Step 6 split.** Four mutations, each against the fixed code: the outcome check disabled → 1/4 failed
(`A_failed_model_call_throws_with_its_classification_and_is_not_a_plan`); the one-step fallback restored → 1/4
(`An_answer_without_a_plan_is_asked_once_more_and_then_fails`); the reminder removed → 2/4 (that test and
`A_plan_given_after_the_reminder_is_the_plan`); `FailPlanning` dropping the failure → 1/4
(`A_failed_planning_fails_the_kobold_with_the_failure`). Every new test is fix-dependent. The two
`PlannerRunIsolationTests` still pass under every mutation: contract pins, not evidence.

**Judgement calls.**
- The task fails rather than running without a plan. Running without one was Drake's earlier fallback for any planning
  exception; for a provider failure it would only repeat the failure at the Kobold's first call, and for a model that
  will not plan it removes step validation and the plan's iteration budget, which is what the finding was about.
- Any other exception while planning (a plan store save, the workspace scan) still runs the task without a plan, as
  before: those are not the planner refusing or failing, and the finding does not cover them.
- One reminder, not more: the criterion names once, and a model that ignores two direct asks is not going to plan.

**Flagged, not fixed.** Drake's catch is covered by the build and by the `Kobold.FailPlanning` test, not by a test
through `ExecuteTaskAsync`: the Kobold factory has no seam for a scripted model, as earlier tasks found → TASK-324 (filed 2026-12-18).

## Progress log

- step 2 — picked; ranked above TASK-295 because it is silent (a failed planner call or a missing plan reads as a planned task and the run starts anyway) on the hot path of every task's planning, and fixable in one place in this repo; TASK-295's handling spans Birko.AI's provider limit and its truncation outcome
- step 3 — verified: held. `CreatePlanAsync` ignored the run's outcome (`RunAsync`) and built the one-step plan whenever no plan was captured; Drake's own catch also ran the task without a plan on any planning exception
- step 3b — not planned, although the task meets two triggers (3 criteria; four files changed): a deviation from the rule, recorded here. The fix was written from the acceptance list
- step 4 — layer: local
- step 5 — fix in Agents/KoboldPlannerAgent.cs, Agents/PlanningFailedException.cs, Models/Agents/Kobold.cs, Orchestrators/Drake.cs; tests in DraCode.KoboldLair.Tests/Agents/PlannerNoPlanTests.cs; suite 1593/1593 green
- step 6 — mutations: failure check off 1/4 failed, fallback plan back 1/4, reminder removed 2/4, FailPlanning dropping the failure 1/4; fix-dependent = all four PlannerNoPlanTests; contract pins = PlannerRunIsolationTests (2)
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
