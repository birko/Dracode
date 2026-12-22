---
id: TASK-334
parent: STORY-061
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [CR-43]
pr: null
github-issue: null
jira-key: null
---

# Kobold planning context: the workspace scan and module APIs out of EnsurePlanAsync

## Context

Filed by TASK-311, which split `Kobold.cs` along the first two of the seams the review named (CR-43): the prompt text
went to `KoboldPromptBuilder`, `RunOutcomePolicy` already stood alone (TASK-282), and the basic plan path was deleted.
`Kobold.cs` is 1,979 lines after it. This is one of the seams left.

`Kobold.EnsurePlanAsync` scans the workspace for the planner and extracts module API signatures
(`ExtractModuleApis`, `ExtractApiSignaturesFromContent`), mixing file-system reading with the planning call.

## Acceptance criteria

- [ ] A `PlanningContextGatherer` class owns the workspace scan and the module API extraction, with its own tests;
      `EnsurePlanAsync` calls it
- [ ] No behaviour change: the existing suite passes

## Out of scope

- The other seams of CR-43 (each its own task)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked at the user's request (2026-12-22, TASK-333–335 now), second of the three
