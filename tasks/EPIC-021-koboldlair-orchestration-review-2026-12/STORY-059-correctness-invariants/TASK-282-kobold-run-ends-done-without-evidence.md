---
id: TASK-282
parent: STORY-059
feature: null
status: todo
priority: P0
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-2, CR-3, CR-4]
pr: null
github-issue: null
jira-key: null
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

- [ ] One place decides Done / Failed / Incomplete / Parked for all three `StartWorking*` paths
- [ ] A plan with any `Failed` step, or a `Skipped` step not skipped because a step it depends on failed, does not
      end Done: the run ends Failed or escalates
- [ ] The no-plan path ends Done only on an outcome that means the model finished
- [ ] Failure is read from `AgentRunOutcome` / `run.Failure`, not from words in the reply; "Fixed error:
      AuthProvider…" as last text ends Done
- [ ] Regression tests for each of the three, failing on the code at 29706be

## Out of scope

- Steps completed with no work behind them (TASK-283)
- A run that ends early with steps open, and how often it may rerun (TASK-288)
- Moving the decision into its own class beyond what this fix needs (TASK-311)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-282` — leave empty until then._
