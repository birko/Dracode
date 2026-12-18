---
id: TASK-297
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-28]
pr: null
github-issue: null
jira-key: null
---

# A Kobold's specification check drops the constraints on one path and never runs on the others

## Context

CLAUDE.md says Kobolds capture the specification version when assigned and detect a change before execution.

- `_assignedSpecificationHash` is never set, so on the no-plan path `EnsureCurrentSpecificationAsync`
  (`Kobold.cs:617-628`) always decides the specification changed and replaces the context with the raw file. That
  drops the "⛔ PROJECT CONSTRAINTS" block Drake put in front of it (`Drake.cs:637`).
- The plan paths (`StartWorkingWithPlanAsync`, `RunPlanStepsAsync`) never call the check, so a specification
  changed while a task waits is not noticed there.

## Acceptance criteria

- [x] The hash and version are recorded when the Kobold is given its specification
- [x] A reload keeps the constraints block (and anything else Drake added around the specification)
- [x] Every run path checks the version before its first model call
- [x] Tests: unchanged specification is not reloaded; a changed one is, with constraints intact, on each path

## Out of scope

- What a running task does when the specification changes under it mid-run
- A run resumed from its saved conversation (TASK-320)

**Wider than filed (re-verified 2026-12-18).** With `Planning:FilterFilesByPlan` on (the default),
`Drake.UpdateKoboldSpecificationWithPlan` rebuilt a planned Kobold's context as the bare specification file plus the
plan's file list, after planning and before the run: every plan run lost Wyrm's guidance with the constraints block,
the analysis, external paths and dependency context. Same root cause (a rebuild from the bare file), fixed here.

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `Kobold.AssignTask` takes the specification's own text as Drake read it (`specificationText`) and records its hash
   and version beside it. Drake passes the file text it read, before wrapping it.
2. `EnsureCurrentSpecificationAsync`: compare against that hash and version. On a change, replace the old text inside
   `SpecificationContext` with the new one, so everything Drake put around it (Wyrm's guidance with the constraints
   block, the analysis, the structure, external paths, dependency context) stays. When the old text is no longer in
   the context, append the new text under a heading rather than replace the context.
3. Call the check in `StartWorkingWithPlanAsync` and `StartWorkingWithPlanEnhancedAsync` before the prompt is built,
   as `StartWorkingAsync` already does.
4. `Reset` clears the recorded text, hash and version.
5. Tests (`KoboldSpecificationCheckTests`), on each of the three paths: an unchanged specification is not reloaded
   (the first prompt is the context as given); a changed one is, with the constraints block intact.

Files: `Models/Agents/Kobold.cs`, `Orchestrators/Drake.cs`, a new test file, CLAUDE.md.

## Outcome

A Kobold now records the specification's own text when Drake assigns it (`Kobold.AssignTask`'s `specificationText`,
with its hash and version), and all three run paths check the file before their first model call. An unchanged
specification leaves the context exactly as Drake built it; a changed one replaces only the old text inside it, so the
"⛔ PROJECT CONSTRAINTS" block and everything else around it stay (when the old text is no longer there, the new text is
appended under a heading). Drake's plan-filtered file list now swaps only the structure section (`Drake.StructureSection`,
one builder for the full and the filtered list) instead of rebuilding the context from the bare file.

**Proof (step 6).** With the old behaviour put back (no hash recorded, the whole context replaced, no check on the plan
paths, the plan update rebuilding from the file), 5 of 7 tests failed: the three
`A_changed_specification_is_reloaded_with_the_constraints_and_the_rest_kept` cases, `An_unchanged_specification_keeps_the_context_drake_gave(NoPlan)`
and `A_plans_file_list_replaces_only_the_structure_section`. Contract pins, not evidence:
`An_unchanged_specification_keeps_the_context_drake_gave(BasicPlan)` and `(EnhancedPlan)`, which passed before because
those paths never checked. Full suite 1587/1587.

**Judgement calls.**
- The plan-filter rebuild was pulled in: it is the same defect and the larger one, since planning is on by default.
- The text is replaced in place rather than the context rebuilt by Drake: the Kobold has no Drake to ask at run time,
  and replacing the recorded text keeps whatever surrounds it without knowing what that is.
- A Kobold given no specification text (the `/kobold` run mode) takes the file as it is at its first check as the
  baseline, rather than treating every run as a change.

**Flagged, not fixed.** TASK-320 (P2): a run resumed from its saved conversation never hears that the specification
changed.

## Progress log

- step 2 — picked; ranked above TASK-290 because it silently drops the project's constraints from a Kobold's prompt (wrong results, unseen), while TASK-290 delays work across projects (slow, visible)
- step 3 — verified: held. `_assignedSpecificationHash` is never set, so the no-plan path always reloads, replacing the whole context with the raw file (Wyrm's constraints block, the analysis, the structure, external paths and dependency context all go); the plan paths never call the check
- step 3b — planned: /tasks plan --no-grill (two files, 4 criteria)
- step 4 — layer: local
- step 3 — rescoped (after planning): the plan-filter rebuild in `Drake.UpdateKoboldSpecificationWithPlan` drops the same context on every plan run; Context updated, criteria unchanged
- step 5 — fix in `Models/Agents/Kobold.cs`, `Orchestrators/Drake.cs`, CLAUDE.md; tests in `Tests/Agents/KoboldSpecificationCheckTests.cs`; suite 1587/1587 green; spawned TASK-320
- step 6 — reverted fix: 5/7 failed; fix-dependent = the five named in the Outcome; contract pins = An_unchanged_specification_keeps_the_context_drake_gave(BasicPlan, EnhancedPlan)
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
