---
id: TASK-324
parent: STORY-059
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# No test can run a Kobold, the planner or the Wyrm delegator on a scripted model, so their callers go untested

## Context

Every agent KoboldLair runs is built by `KoboldLairAgentFactory.Create` (`DraCode.KoboldLair/Agents/AgentFactory.cs:22`),
which turns a provider *name* and its configuration into a live provider. That includes the Kobold
(`Factories/KoboldFactory.cs:75`), the planner (`Factories/DrakeFactory.cs:286`) and the Wyrm delegator
(`Orchestrators/WyrmRunner.cs`). A test can build an agent on a scripted `ILlmProvider` directly, but cannot reach
code that builds its agent through the factory. Two fixes closed with the gap recorded in their Outcome:

- **TASK-284:** Drake's `catch (PlanningFailedException)` in `ExecuteTaskAsync`, which fails the task with the
  planner's failure, is covered by the build and a direct test on `Kobold.FailPlanning`, not by a task run.
- **TASK-298:** `WyrmRunner.GetRecommendationAsync` and `RunAsync` read the delegator's per-run selection; tested
  through `WyrmAgent` directly, not through the runner.

TASK-295 (a reply cut at the output limit) and TASK-294 (a malformed tool call) need the same: a Kobold run on a
scripted model.

## Acceptance criteria

- [ ] A test can make `KoboldLairAgentFactory` build agents on a provider it supplies (for example an optional
      override from provider name to `ILlmProvider`), without changing what production builds; the override is
      not reachable from configuration
- [ ] Test: `ExecuteTaskAsync` on a task whose planner model call fails leaves the task Failed with "Planning
      failed: …" and the provider's `LlmFailure`, and no Kobold run starts (TASK-284's gap)
- [ ] Test: two `WyrmRunner.GetRecommendationAsync` calls running at once each return their own agent type
      (TASK-298's gap)
- [ ] Each new test is shown to fail with the fix it guards reverted

## Out of scope

- Splitting `Drake` or `Kobold` (TASK-310, TASK-311)
- The Kobold run tests TASK-295 and TASK-294 need: they come with those tasks, on this seam

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-324` — leave empty until then._
