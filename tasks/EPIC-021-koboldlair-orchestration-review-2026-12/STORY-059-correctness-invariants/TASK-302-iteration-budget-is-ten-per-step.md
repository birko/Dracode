---
id: TASK-302
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-33]
pr: null
github-issue: null
jira-key: null
---

# A plan run's iteration limit is ten per step whatever the configured maximum

## Context

`Kobold.cs:1271-1272` (and 1036-1041) computes `perStepBudget = min(maxIterations / totalSteps + 2,
MaxIterationsPerStep)` and runs for `perStepBudget × totalSteps`. `MaxIterationsPerStep` defaults to 10 and no
KoboldLair setting changes it. A two-step plan therefore gets 20 iterations and a one-step plan 10, counting the
`reflect` and `update_plan_step` calls, whatever `maxIterations` says. Short plans for hard steps run out; the
task is then an incomplete run.

## Acceptance criteria

- [x] The limit is documented and settable (`KoboldLair:Planning` or the agent's options), and the configured
      maximum is honoured for short plans
- [x] `reflect` and `update_plan_step` turns do not use up a step's working budget, or the budget allows for them
- [x] A test pins the budget for plans of 1, 2 and 10 steps

## Out of scope

- What happens when the limit is reached (TASK-288)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `KoboldLair:Planning:IterationsPerStep` (default 10): the turns a plan step is allowed, its `reflect` (every third
   turn) and `update_plan_step` turns included; `KoboldFactory` sets it as each Kobold agent's `MaxIterationsPerStep`
   on a copy of its options.
2. `Kobold.PlanIterationBudget(maxIterations, steps, perStep)` = `max(maxIterations, steps × perStep)`, used by both plan
   paths: a short plan gets the configured maximum (`Iterations:MaxKoboldIterations`, 100), a long one its per-step
   allowance. It replaces `min(maxIterations / steps + 2, perStep) × steps`.
3. Tests: the budget for 1, 2, 10 and 20 steps at the configured 100; the factory passes the setting to the Kobold's
   options; a one-step plan run is allowed more than 10 turns.

## Outcome

**The fix.** A plan run was allowed `min(max / steps + 2, MaxIterationsPerStep) × steps` turns, with Birko's
`MaxIterationsPerStep` (10) out of KoboldLair's reach: a one-step plan had 10 turns and a two-step plan 20, `reflect` and
`update_plan_step` included, though `Iterations:MaxKoboldIterations` is 100. Now `Kobold.PlanIterationBudget` gives a
plan run `max(MaxKoboldIterations, steps × IterationsPerStep)`, on both plan paths, and the new
`KoboldLair:Planning:IterationsPerStep` (default 10, documented in CLAUDE.md and `appsettings.json`) is set on each
Kobold's options by `KoboldFactory`, on a copy, since the default options are shared.

| Steps | Before | Now (max 100, 10 a step) |
|---|---|---|
| 1 | 10 | 100 |
| 2 | 20 | 100 |
| 10 | 100 | 100 |
| 20 | 140 | 200 |

**Step 6, the mutation proof** (`PlanIterationBudgetTests`, 8 tests), every mutation restored after:
- The old formula in `PlanIterationBudget`: 4/8 failed — the 1-, 2- and 20-step budget cases and
  `A_one_step_plan_may_take_more_than_ten_turns_when_more_are_configured`.
- The setting not applied by the factory: 1/8 — `The_factory_gives_each_Kobold_the_configured_turns_a_step_without_changing_the_shared_options`.
- The shared options changed in place: 1/8 — the same test.
- The old formula on the enhanced path only: 1/8 — the one-step run test; on the basic path only: 1/8 —
  `The_basic_plan_path_allows_the_same`.
- The 10-step and 0-step budget cases passed under every mutation: **contract pins, not evidence** (both formulas give
  100 there).

**Judgement calls.**
- Criterion 2 is met by the budget allowing for the `reflect` and `update_plan_step` turns rather than not counting
  them: a short plan now has the configured maximum, and the per-step allowance for a long plan is documented as
  including them. Not counting them would need Birko's run loop to tell tool kinds apart.
- `IterationsPerStep` keeps 10: a long plan already gets more than before (200 against 140 at 20 steps).
- The configured maximum is a floor for plan runs, not a cap: a plan longer than it covers gets its per-step
  allowance, as the old formula's `+ 2` a step already exceeded it.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked; ranked above TASK-300 because every one- or two-step plan on the default path is capped at 10 or 20 turns (reflect and update_plan_step included) whatever is configured, so hard short steps end unfinished and spend the task's attempts, where TASK-300 reaches only projects with external paths; TASK-322 delays other projects rather than giving a wrong result
- step 3 — verified: held. Configured `MaxKoboldIterations` is 100; `min(100 / steps + 2, 10) × steps` gives 10 for one step, 20 for two, 100 only from ten steps; Birko's `MaxIterationsPerStep` (10) has no KoboldLair setting
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (several files, three criteria)
- step 4 — layer: local
- step 5 — fix in Models/Agents/Kobold.cs, Factories/KoboldFactory.cs, Models/Configuration/KoboldLairConfiguration.cs, appsettings.json; tests in DraCode.KoboldLair.Tests/Agents/PlanIterationBudgetTests.cs; 8/8 targeted green
- step 6 — mutations: old formula 4/8; setting not applied 1/8; shared options changed 1/8; old formula on the enhanced path 1/8, on the basic path 1/8; fix-dependent = the 1-, 2- and 20-step cases, both run tests, the factory test; contract pins = the 10- and 0-step cases; full suite 1629/1629
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
