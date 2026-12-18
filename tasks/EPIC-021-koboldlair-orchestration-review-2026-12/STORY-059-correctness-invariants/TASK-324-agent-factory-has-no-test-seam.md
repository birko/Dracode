---
id: TASK-324
parent: STORY-059
feature: null
status: done
picked-by: fix-next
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

- [x] A test can make `KoboldLairAgentFactory` build agents on a provider it supplies (for example an optional
      override from provider name to `ILlmProvider`), without changing what production builds; the override is
      not reachable from configuration
- [x] Test: `ExecuteTaskAsync` on a task whose planner model call fails leaves the task Failed with "Planning
      failed: …" and the provider's `LlmFailure`, and no Kobold run starts (TASK-284's gap)
- [x] Test: two `WyrmRunner.GetRecommendationAsync` calls running at once each return their own agent type
      (TASK-298's gap)
- [x] Each new test is shown to fail with the fix it guards reverted

## Out of scope

- Splitting `Drake` or `Kobold` (TASK-310, TASK-311)
- The Kobold run tests TASK-295 and TASK-294 need: they come with those tasks, on this seam

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `KoboldLairAgentFactory.UseProviders(resolve)` (internal, tests only): for the calling async flow, `resolve(provider,
   agentType)` may hand a provider in place of the one the name would build. Held in an `AsyncLocal`, so tests running
   in parallel never see each other's, and restored on dispose. Read in `CreateBaseProvider` (every path that builds a
   provider by name: the KoboldLair agents, tracked agents, `CreateLlmProvider`) and on the untracked Birko path
   (`AgentRegistration.Create`, which Kobolds take without a rate limiter or cost tracker). Not reachable from
   configuration.
2. Test (TASK-284's gap): a Drake built by `DrakeFactory`, its planner's model failing with a 429: `ExecuteTaskAsync` leaves
   the task Failed with "Planning failed" and the failure's category, and the Kobold's model is never called.
3. Test (TASK-298's gap): two `WyrmRunner.GetRecommendationAsync` calls at once, each on its own scripted model, each
   return their own agent type.
4. Each test shown failing with the fix it guards reverted (TASK-284's catch in Drake; TASK-298's per-run capture).

## Outcome

**The seam.** `KoboldLairAgentFactory.UseProviders((provider, agentType) => …)` (internal, tests only) hands a test's
`ILlmProvider` in place of the one a provider name would build, for the calling async flow: an `AsyncLocal`, so tests
running in parallel never see each other's, restored on dispose, and nothing in configuration reaches it. It is read in
`CreateBaseProvider` (the KoboldLair agents, tracked agents, `CreateLlmProvider`) and on the untracked Birko path
(`AgentRegistration.Create`, which a Kobold takes without a rate limiter or cost tracker). Production builds what it
built before: with no scope open the resolver is null.

**The gaps it closes** (`ScriptedModelSeamTests`, 4 tests):
- TASK-284's: a Drake built by `DrakeFactory`, its planner's model answering 429, leaves the task Failed with "Planning
  failed: …" and the failure's category, the planner called once and the Kobold's model never.
- TASK-298's: two `WyrmRunner.GetRecommendationAsync` calls at once, held so one selects, then the other, then the first
  reads its result, each return their own agent type.
- A Kobold built by `KoboldFactory` gets the scripted model; a disposed scope hands nothing in.

**Step 6, criterion 4** (each mutation restored after):
- TASK-284's catch in Drake removed (the generic catch runs the task without a plan): 1/4 failed — the planner test.
- TASK-298's capture made process-wide again: 1/4 — the two-recommendations test.
- The seam off in `CreateBaseProvider`: 2/4 — both of the above (the planner test then reaches a real provider).
- The seam off on the untracked path: 1/4 — `A_Kobold_built_by_its_factory_gets_the_scripted_model`.
- `Without_the_scope_a_provider_name_builds_its_own_provider`: a **contract pin, not evidence**.

**Judgement calls.**
- A per-flow hook rather than an injected provider factory: every caller of the static factory would have needed a new
  parameter for test use only. The `AsyncLocal` keeps parallel tests apart, the same pattern as the plan and selection
  captures.
- TASK-284's and TASK-298's Outcomes keep their notes; this task is where the gaps closed.

**Flagged, not fixed.** TASK-300's Drake-side choice of note can now be tested → TASK-326.

## Progress log

- step 2 — picked (the user, 2026-12-18): coverage, not a defect; it closes the test gaps TASK-284, TASK-298 and TASK-300 recorded
- step 3 — verified: held. Every agent is built by `KoboldLairAgentFactory.Create` from a provider name (Kobolds through `KoboldFactory`, the planner through `DrakeFactory`, the delegator through `WyrmRunner`); no test can put a scripted model there
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (several files, four criteria)
- step 4 — layer: local
- step 5 — seam in Agents/AgentFactory.cs; tests in DraCode.KoboldLair.Tests/Services/ScriptedModelSeamTests.cs; 4/4 targeted green; spawned TASK-326
- step 6 — TASK-284 catch reverted 1/4; TASK-298 capture process-wide 1/4; seam off base provider 2/4; seam off untracked 1/4; fix-dependent = the planner, recommendations and Kobold tests; contract pins = the disposed-scope test; full suite 1671/1671
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
