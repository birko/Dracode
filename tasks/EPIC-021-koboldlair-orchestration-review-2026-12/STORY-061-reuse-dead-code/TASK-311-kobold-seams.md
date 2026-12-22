---
id: TASK-311
parent: STORY-061
feature: null
status: in-progress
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

- [ ] `KoboldPromptBuilder` and `RunOutcomePolicy` are classes of their own with their own tests
- [ ] The basic plan path is removed or folded into the enhanced one, with the choice and its reason in the notes
- [ ] No behaviour change beyond that: the existing suite passes
- [ ] The remaining seams are done or filed as their own tasks

## Out of scope

- The defects themselves (TASK-282, TASK-283, TASK-297)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-311` — leave empty until then._

## Progress log

- step 2 — picked; ranked above TASK-310 because both are P2 refactors with no failure mode, and this one is the smaller and more self-contained (Kobold.cs 2,802 lines against Drake.cs 5,167; RunOutcomePolicy already stands alone since TASK-282)
