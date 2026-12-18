---
id: TASK-326
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Which external-location note a Drake gives its Kobolds has no test

## Context

Spawned from TASK-324, which made it testable. TASK-300 had Drake tell Kobolds of a project with external paths to
confirm a new location with `ask_human` on plan runs and not to create one without (`Drake.ExternalLocationNote`,
chosen in the summon path by `_planningEnabled && _planService != null && _plannerAgent != null`). The note's text is
tested; the Drake-side choice is one line covered only by the build, since no test could summon a Kobold through a
Drake on a scripted model. `KoboldLairAgentFactory.UseProviders` (TASK-324) now lets one.

## Acceptance criteria

- [x] A Drake with planning on, for an imported project (`IsExistingProject`), hands its Kobold a specification
      context naming `ask_human`; with planning off, the note that forbids the new location
- [x] The test fails with the choice inverted

## Out of scope

- The note's wording (TASK-300)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-326` — leave empty until then._

## Outcome

**The test.** `ExternalLocationNoteTests` summons a Kobold through a Drake for an imported project (`IsExistingProject`):
with planning on (a plan service and a planner, the condition `SummonKoboldAsync` reads) its specification context
holds the note naming `ask_human`; with planning off, the note that forbids a new location, and no `ask_human` at all.
No production code changed: the choice TASK-300 made is now pinned.

**Step 6** (2 tests), each mutation restored after: the choice inverted, 2/2 failed; `ask_human` named on every run,
1/2 — `Without_plan_runs_it_is_told_not_to_create_one`. Full suite 1675/1675 (against Birko `a766336e`, as TASK-317).

**Judgement calls.** The Kobold is summoned with `SummonKoboldAsync` directly rather than through a run: the note is in
the context it is assigned, and the run adds nothing to it. The planner's model is never called.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked (the user asked for 317, 323 and 326, 2026-12-18)
- step 3 — verified: held. `SummonKoboldAsync` picks the note with `_planningEnabled && _planService != null && _plannerAgent != null`; only the note's text has a test (TASK-300)
- step 3b — not planned: one test file, two criteria, no feature:, no unknowns
- step 4 — layer: local (a test)
- step 5 — tests in DraCode.KoboldLair.Tests/Services/ExternalLocationNoteTests.cs; 2/2 green; no production change
- step 6 — choice inverted 2/2; ask_human always 1/2; fix-dependent = both; contract pins = none; full suite 1675/1675
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
