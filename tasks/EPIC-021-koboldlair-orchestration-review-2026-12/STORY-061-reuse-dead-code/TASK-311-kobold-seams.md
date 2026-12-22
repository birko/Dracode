---
id: TASK-311
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-43]
pr: null
github-issue: null
jira-key: null
---

# Kobold.cs is 2,762 lines with three run paths that each decide Done: split it along its seams

## Context

`Models/Agents/Kobold.cs` holds the run paths (`StartWorkingAsync`, `StartWorkingWithPlanAsync`,
`StartWorkingWithPlanEnhancedAsync` / `RunPlanStepsAsync`), about 800 lines of prompt text (lines 1612-2419),
checkpoint resume, planning-context gathering and the specification check. The three run paths each decide the
run's result and already disagree (TASK-282).

Seams the review named:

- `KoboldPromptBuilder`: pure text, with a size budget (TASK-296, TASK-306);
- `RunOutcomePolicy`: the one place that decides Done / Failed / Incomplete / Parked;
- `PlanResume`: `LoadResumableCheckpointAsync`, the resume message, `SaveStateOnShutdownAsync`;
- `PlanningContextGatherer`: `EnsurePlanAsync`'s workspace scan and `ExtractModuleApis`;
- `StepTracker`: the run hooks, with a batch's own view of "my steps";
- `SpecificationWatch`: the version and hash check (TASK-297).

The basic plan path duplicates the enhanced one with fewer guarantees (it saves only the plan); decide whether it
is deleted or becomes the enhanced path with step detection off.

## Acceptance criteria

- [x] `KoboldPromptBuilder` and `RunOutcomePolicy` are classes of their own with their own tests
- [x] The basic plan path is removed or folded into the enhanced one, with the choice and its reason in the notes
- [x] No behaviour change beyond that: the existing suite passes
- [x] The remaining seams are done or filed as their own tasks

## Out of scope

- The defects themselves (TASK-282, TASK-283, TASK-297)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. **Delete the basic plan path** (decided by the user 2026-12-22, after measuring it: with every basic plan run sent
   through the enhanced path the suite stayed 1752/1752; the basic path offered only a way to turn automatic step
   detection off, and lacked conversation resume, mid-run revision notes, `modify_plan`, parallel mode and stale
   checkpoint cleanup; nothing set `UseEnhancedExecution` false).
   - `Kobold.StartWorkingWithPlanEnhancedAsync` becomes `StartWorkingWithPlanAsync`, the one plan run; the old basic
     method's plan-less part stays as the private no-plan fallback (`RunWithoutPlanAsync`), used when no plan exists
     (also `/kobold` ad-hoc runs).
   - Drake loses its basic branch and `useEnhancedExecution`; parallel mode keys on planning being on, as before.
   - `Planning:UseEnhancedExecution` is retired: a configuration still setting it false is warned about at startup
     and ignored; removed from `appsettings.json`.
2. **`KoboldPromptBuilder`**: the prompt text (`BuildFullPromptWithPlanAsync` through `AppendFileLocationGuidelines`)
   moves to its own class built over the Kobold; `Kobold` keeps a one-line call. Its tests: the existing prompt tests
   (`KoboldPromptTests`, `WebStackPromptTests`, `FirstPromptBudgetTests`) re-pointed at it.
3. `RunOutcomePolicy` already stands alone with `KoboldRunVerdictTests` (TASK-282): checked, nothing to move.
4. File the other seams as their own tasks: `PlanResume`, `PlanningContextGatherer`, `StepTracker`,
   `SpecificationWatch`.
5. CLAUDE.md: the Kobold bullets naming the basic path or `UseEnhancedExecution`.
## Outcome

`Kobold.cs` went from 2,802 to 1,979 lines, and a run with a plan now has one path instead of two.

- **The basic plan path is deleted.** The user decided this on 2026-12-22, after it was measured: with every basic
  plan run sent through the enhanced path, the suite stayed 1752/1752. The basic path's only extra was a way to turn
  automatic step detection off. It lacked conversation resume, revision notes during a run, `modify_plan`, parallel
  mode and stale-checkpoint cleanup, and nothing set `UseEnhancedExecution` false.
  - `StartWorkingWithPlanEnhancedAsync` is now `StartWorkingWithPlanAsync`, the one plan run.
  - What the basic method did with no plan is kept as the private `RunWithoutPlanAsync`, for a task with no plan and
    for an ad-hoc `/kobold` run.
  - Drake lost its basic branch and its `useEnhancedExecution` parameter. Parallel mode still needs planning on.
  - `Planning:UseEnhancedExecution` is now a nullable setting that is only read for a warning: if it is false,
    `DrakeFactory` logs that it is ignored. It was removed from `appsettings.json`.
- **`KoboldPromptBuilder`** (`Models/Agents/KoboldPromptBuilder.cs`, 738 lines) holds the first prompt's text. That
  covers the execution rules, integration protocol, file placement rules, workspace state, insights, module APIs,
  specification, plan section and task. It reads the Kobold's assignment and changes nothing on it.
  `Kobold.BuildFullPromptWithPlanAsync` is a one-line call to it. `KoboldPromptTests` and `WebStackPromptTests` now
  test the builder directly.
- **`RunOutcomePolicy`** was already a class of its own with `KoboldRunVerdictTests` (TASK-282), so nothing moved.
- **The remaining seams.** StepTracker is `Kobold.RunHooks.cs` (TASK-125), which with TASK-325 gives a batch its own
  view of its steps. Filed as their own tasks: PlanResume (TASK-333), PlanningContextGatherer (TASK-334) and
  SpecificationWatch (TASK-335).

**Tests.**
- Removed as duplicates once one path was left: the basic-path copies in `KoboldRunVerdictTests`, `PlanIterationBudgetTests`,
  `KoboldRunHooksTests` and `TruncatedReplyTests`, and the `enhanced` parameters in `PlanCoherenceTests` and
  `ReflectionSettingsTests`.
- `KoboldSpecificationCheckTests` and `KoboldToolNamesTests` now cover a plan run whose task has no plan.
- New tests: two `KoboldPromptTests` cases (a task without a plan; building the prompt changes nothing and is the
  prompt the Kobold uses) and `RetiredEnhancedExecutionTests` (3 cases).

**Proof that the new tests can fail.** Four mutations, each reverted and checked with `cmp`. Each one failed exactly
1 of the 61 tests in the affected classes:

| Mutation | Test that failed |
|---|---|
| The warning removed | `A_configuration_still_turning_it_off_is_warned_that_it_is_ignored` |
| A run without a plan marked Done whatever its result | `A_plan_run_whose_task_has_no_plan_that_ran_out_of_iterations_is_not_done` |
| The prompt's "keep the specification in mind" line dropped | `A_task_without_a_plan_gets_no_plan_section_and_is_told_to_keep_the_specification_in_mind` |
| The Kobold not passing its own arguments to the builder | `Building_the_prompt_changes_nothing_on_the_kobold_and_the_kobold_uses_the_builder` |

The moved prompt tests and the run-path tests are contract pins: they passed before and after the move, so they show
that nothing changed, not that the new code is right. Suite: 1750/1750.

**Judgement calls.**
- `KoboldPromptBuilder` is built over the Kobold, reading its assignment through forwarding properties, rather than
  taking a copy of the inputs as a record. A record would have meant rewriting 700 lines of moved text, the riskier
  option for a change meant to alter no behaviour. The builder never writes to the Kobold, and a test pins that.
- The planning-context, resume and specification seams were filed rather than done here, to keep this change reviewable.

**Flagged, not fixed:** TASK-332. A plan run whose task got no plan can be told to confirm a location with
`ask_human`, which it does not hold. This also happened on the basic path before it was removed. The new
`KoboldToolNamesTests` case found it, and that test uses the note without `ask_human` until TASK-332 is fixed.

## Progress log

- step 2 — picked; ranked above TASK-310 because both are P2 refactors with no failure mode, and this one is the smaller and more self-contained (Kobold.cs 2,802 lines against Drake.cs 5,167; RunOutcomePolicy already stands alone since TASK-282)
- step 3 — verified: held. RunOutcomePolicy already its own class (TASK-282); the basic path is reached by `UseEnhancedExecution: false` and as the no-plan fallback (enhanced path with no plan, `/kobold` ad-hoc). Measured before deciding: basic plan runs rerouted to the enhanced path, suite 1752/1752
- step 3b — planned by hand (more than one file, 4 criteria); decision taken by the user: delete the basic path and the setting
- step 4 — layer: local
- step 5 — basic plan path deleted (Kobold, Drake, DrakeFactory, configuration, appsettings); prompt text moved to KoboldPromptBuilder; tests re-pointed and deduplicated, 5 new; TASK-332 spawned (ask_human named on a run without a plan); TASK-333–335 filed; CLAUDE.md and docs/Kobold-System.md updated; suite 1750/1750
- step 6 — 4 mutations, each 1/61 failed; fix-dependent = the 4 tests named in the Outcome; contract pins = the moved prompt tests and the run-path tests
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
