---
id: TASK-282
parent: STORY-059
feature: null
status: done
priority: P0
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-2, CR-3, CR-4]
pr: null
github-issue: null
jira-key: null
picked-by: fix-next
---

# A Kobold's run ends Done on failed steps or an unfinished run, and Failed on the word "provider"

## Context

`Kobold.cs` decides a run's result in three places, and they disagree.

- **CR-2, failed steps count as finished.** `Kobold.cs:1110` (also about 1323 and 2568) computes `allStepsComplete`
  as every step being `Completed`, `Skipped` or `Failed`, then sets `KoboldStatus.Done`. A run that marks every step
  failed is Done; `UpdatePlanStepTool` (about line 431) even replies "Plan execution complete".
- **CR-3, the no-plan path ignores how the run ended.** `StartWorkingAsync` (`Kobold.cs:704-731`) calls
  `Agent.RunWithOutcomeAsync`, keeps `run.Failure`, and never reads `run.Outcome`: max iterations, a cut reply or an
  empty reply all become Done.
- **CR-4, failure is read from text.** `ExtractErrorFromMessages` (`Kobold.cs:2632`) fails a run whose last
  assistant text contains "error:" and "provider", so "Fixed error: AuthProvider was null" fails good work.

With the lifecycle layer off nothing stands behind this Done (the acceptance check does not run).

## Acceptance criteria

- [x] One place decides Done / Failed / Incomplete / Parked for all three `StartWorking*` paths
- [x] A plan with any `Failed` step, or a `Skipped` step not skipped because a step it depends on failed, does not
      end Done: the run ends Failed or escalates
- [x] The no-plan path ends Done only on an outcome that means the model finished
- [x] Failure is read from `AgentRunOutcome` / `run.Failure`, not from words in the reply; "Fixed error:
      AuthProvider…" as last text ends Done
- [x] Regression tests for each of the three, failing on the code at 29706be

## Out of scope

- Steps completed with no work behind them (TASK-283)
- A run that ends early with steps open, and how often it may rerun (TASK-288)
- Moving the decision into its own class beyond what this fix needs (TASK-311)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Drafted 2026-12-16 by /fix-next (`/tasks plan --no-grill`: five criteria, more than one file)._

1. New `Models/Agents/RunOutcomePolicy.cs`: `Decide(outcome, detail, stopReason, plan, parked, conversation)` returns a
   `RunVerdict` (Done / Failed with its error / Incomplete / Parked). Order: parked; `LlmFailed` / `NotConfigured`
   (error from the run's detail, not the reply); with a plan, a `Failed` step or a step skipped as
   `PlanCoherence.BlockedPrefix` fails it, an open step is Incomplete, else Done; without one, only `Completed` with
   something done (a tool call or a non-empty reply) is Done, any other outcome fails with what happened.
2. `Kobold.cs`: the three `StartWorking*` paths call it and act on the verdict; `RunPlanStepsAsync` hands back its
   outcome; `ExtractErrorFromMessages` / `HasErrorInMessages` go. A Failed verdict marks the plan failed (the next run
   plans afresh, `Kobold.cs:786`), so a plan with a failed step is never marked Completed.
3. `UpdatePlanStepTool`'s "Plan execution complete" reply says the task ends failed while a step is failed.
4. Tests in `DraCode.KoboldLair.Tests/Agents/RunOutcomePolicyTests.cs`: the policy's table, and each of the three
   paths through a scripted provider (failed steps, max iterations and an empty reply without a plan, "Fixed error:
   AuthProvider was null" ending Done).

## Outcome

**The fix.** How a Kobold's run ended was decided three times over, and each time wrongly in a different way: a plan
whose steps had failed counted as finished, a run without a plan was Done however it stopped, and any reply containing
"error:" and "provider" failed good work. Now one class, `RunOutcomePolicy` (`Models/Agents/RunOutcomePolicy.cs`),
decides for all three run paths from how Birko says the run stopped (`AgentRunOutcome`) and from the plan's steps:

- a failed LLM call or an unconfigured provider fails the run (its error from the run's detail, not the reply);
- with a plan, a `Failed` step, or a step skipped because a step it depends on failed, fails the run and marks the plan
  failed, so the retry plans afresh (`Kobold.cs:786`); an open step leaves the Kobold Working, as before; otherwise Done;
- without a plan, only `Completed` with a tool call or a non-empty reply is Done; running out of iterations, a reply cut
  at the output limit, a missing tool call, a hook stop or another stop reason fails it, saying which.

`ExtractErrorFromMessages` is gone. `update_plan_step` no longer replies "Plan execution complete" while a step has
failed: it says the task will end as failed unless that work is done. CLAUDE.md records the rule under Kobold.

**Proof (step 6).** With `Kobold.cs` and `UpdatePlanStepTool.cs` put back as on main (the policy class and the tests
kept), 9 of the 14 new tests in `DraCode.KoboldLair.Tests/Agents/KoboldRunVerdictTests.cs` fail:
`The_enhanced_plan_path_fails_a_run_whose_step_failed`, `The_basic_plan_path_fails_a_run_whose_step_failed`,
`Update_plan_step_does_not_call_a_plan_with_a_failed_step_complete`,
`A_run_without_a_plan_that_ran_out_of_iterations_is_not_done`, `A_run_without_a_plan_that_got_only_an_empty_reply_is_not_done`,
`A_run_without_a_plan_cut_at_the_output_limit_is_not_done`,
`The_basic_plan_path_without_a_plan_that_ran_out_of_iterations_is_not_done`,
`A_reply_mentioning_an_error_and_a_provider_does_not_fail_a_run_without_a_plan`,
`A_reply_mentioning_an_error_and_a_provider_does_not_fail_a_plan_run`. The other 5 pass either way and are contract
pins, not evidence: `A_run_without_a_plan_that_worked_and_ended_its_turn_is_done`,
`A_model_call_that_fails_still_fails_the_run_with_the_providers_error`, and three that call the policy directly
(`A_step_skipped_because_a_step_it_depends_on_failed_fails_the_plan`,
`A_step_skipped_for_a_reason_of_its_own_still_lets_the_plan_finish`, `A_task_waiting_on_a_person_is_parked_whatever_the_run_did`),
which test the new class and so cannot fail on the old wiring. The dependency-skip rule is proved only by its unit test:
no path test reaches a skipped-for-a-failure step with no failed step beside it. Full suite 1522/1522.

**Judgement calls.**

- *A run without a plan that did not finish fails rather than staying Working.* Staying Working would hand it to orphan
  recovery, which reruns it with no counter at all (TASK-288's loop); Failed goes through failure recovery, which retries
  with backoff and gives up after five. The stricter choice, a permanent failure, was rejected: running out of iterations
  or a cut reply is often fixed by trying again.
- *An empty `end_turn` with no tool call is a failure*, beside the outcome. Birko reports it as `Completed`, and the
  finding names it, so the outcome alone could not meet the criterion.
- *A failed step fails the run at once, with no escalation of its own.* The criterion allows either; escalation would
  need a decision path the no-plan and basic paths lack, and failure already routes to retries and, with the lifecycle
  layer on, a fix task.
- *The basic plan path stays.* Folding it into the enhanced one is TASK-311's choice; it now decides the same way.

**Flagged, not fixed.** Nothing new. TASK-311's `RunOutcomePolicy` seam now exists as this class; its remaining seams
are still its own. How often an incomplete run may rerun is TASK-288; a cut reply's own handling is TASK-295.

## Progress log

- step 2 — picked; ranked above TASK-285 because both are silent wrong results (a Done that is not true), but this one is reached on every Kobold run, while TASK-285 needs a Critical verification step that fails
- step 3 — verified: held as written; the enhanced path (`Kobold.cs:1293`) reads the reply's words too, and an empty `end_turn` is Birko's `Completed`, so the no-plan path needs "something done" beside the outcome
- step 3b — planned: /tasks plan --no-grill (5 criteria, more than one file)
- step 4 — layer: local (Birko already reports the outcome; KoboldLair ignores it)
- step 5 — fix in `Models/Agents/RunOutcomePolicy.cs` (new), `Models/Agents/Kobold.cs`, `Agents/Tools/UpdatePlanStepTool.cs`, CLAUDE.md; tests in `DraCode.KoboldLair.Tests/Agents/KoboldRunVerdictTests.cs`; suite 1522/1522 green
- step 6 — reverted fix (Kobold.cs, UpdatePlanStepTool.cs): 9/14 failed; fix-dependent = the 9 named in Outcome; contract pins = the 5 named in Outcome
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
