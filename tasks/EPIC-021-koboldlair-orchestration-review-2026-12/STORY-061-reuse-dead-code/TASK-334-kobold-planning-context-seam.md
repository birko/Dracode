---
id: TASK-334
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [CR-43]
pr: 257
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

- [x] A `PlanningContextGatherer` class owns the workspace scan and the module API extraction, with its own tests;
      `EnsurePlanAsync` calls it
- [x] No behaviour change: the existing suite passes

## Out of scope

- The other seams of CR-43 (each its own task)

## Human test plan

N/A — fully covered by automated tests.
## Outcome

What a task's planner is given now comes from its own class, `PlanningContextGatherer`
(`Models/Agents/PlanningContextGatherer.cs`). It returns a `PlanningContext` record: the workspace's files, the files
other Kobolds are working on and what each is for, related plans, insights from similar tasks (other projects' when
there are few), best practices, and the module APIs merged with other branches'.

- **`EnsurePlanAsync`** calls it and hands the result to the planner. `Kobold.cs` went from 1,917 to 1,706 lines.
- **The API extraction moved with it.** `ExtractModuleApis` now uses `ExtractApiSignaturesFromContent` instead of
  repeating its per-line rules, with the same result (20 signatures a file, cut at 120 characters).
  `UpdatePlanStepTool` calls `PlanningContextGatherer.ExtractApiSignaturesFromContent`.
- **No behaviour change.** The gatherer takes plain values (workspace path, project, task, agent type, the two
  planning contexts), not the Kobold, so it can be tested on its own. The two planning contexts are kept as they
  were: the one Drake passes to `EnsurePlanAsync` gives files in use and insights, and the Kobold's own gives other
  branches' module exports.

**Tests.** `PlanningContextGathererTests` has 6 cases: each language's API by relative path (with `node_modules` and a
Markdown file skipped); the 20-signature and 120-character limits; no shared context; another branch's APIs added with
the workspace's own winning; a shared context's parts all given; a missing workspace.

**Proof that the tests can fail.** Three mutations against 51 tests (these 6, plus `KoboldPlannerReadToolsTests`,
`TaskRefinementTests` and the `UpdatePlanStep` tests), each reverted and checked with `cmp`:

| Mutation | Test that failed |
|---|---|
| Another branch's APIs overwrite the workspace's own | `Another_branchs_apis_are_added_and_the_workspaces_own_win` |
| `node_modules` read | `Each_language_gives_its_public_api_by_path_relative_to_the_workspace` |
| Other branches' APIs read from the wrong planning context | `Another_branchs_apis_are_added_and_the_workspaces_own_win` |

Each failed 1 of 51. The other gatherer cases are contract pins on the moved code. Suite: 1772/1772.

**Flagged, not fixed:** TASK-336. The extraction's filter checks substrings of the full path, so a workspace under any
folder whose name contains "test", "bin" or "obj" gets no module APIs. I kept it as it was here, since this task changes
no behaviour.

## Progress log

- step 2 — picked at the user's request (2026-12-22, TASK-333–335 now), second of the three
- step 3 — verified: held (EnsurePlanAsync gathered the workspace state, learning context and module APIs inline)
- step 3b — not planned: two files, 2 criteria, no feature:, no unknowns (the TASK-311 pattern)
- step 4 — layer: local
- step 5 — PlanningContextGatherer.cs; Kobold.EnsurePlanAsync and UpdatePlanStepTool call it; tests in PlanningContextGathererTests (6); TASK-336 spawned; CLAUDE.md; suite 1772/1772
- step 6 — 3 mutations, each 1/51 failed; fix-dependent = the tests named in the Outcome; contract pins = the other gatherer tests
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
