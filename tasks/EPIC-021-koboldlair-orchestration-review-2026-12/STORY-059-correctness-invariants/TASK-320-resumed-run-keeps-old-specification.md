---
id: TASK-320
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# A run resumed from its saved conversation works from the specification as it was, never hearing it changed

## Context

Spawned from TASK-297. Every run path now checks the specification before its first model call and, on a change,
replaces its text in `Kobold.SpecificationContext`. A plan run that resumes from its conversation checkpoint
(`Kobold.RunPlanStepsAsync`, `LoadResumableCheckpointAsync`) does not send that context again: the model gets the
restored conversation, whose first message carries the specification as it was when the task first ran, and a resume
message that says nothing about the change. So a task stopped (a person's question, a restart, an escalation) while the
specification changed carries on against the old one.

## Acceptance criteria

- [x] A resumed run whose specification changed since its checkpoint is told so before it continues, with the current
      specification text (or what changed), and with the constraints block intact
- [x] A resumed run whose specification did not change is told nothing new
- [x] Test with a saved checkpoint and a changed specification file

## Out of scope

- A specification that changes while a run is going (between two model calls)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `Kobold.SpecificationChangeNote(restored)`: when no user message of the restored conversation holds the
   specification text this run was given (`_assignedSpecificationText`), the specification changed since the
   checkpoint; the note says so and carries `SpecificationContext` whole (the constraints block with it). Null when a
   message holds it (unchanged, or already told on an earlier resume), and when the text is not inside the context
   verbatim (nothing to compare).
2. `RunPlanStepsAsync`'s resume puts the note ahead of the resume message.
3. Tests (`DraCode.KoboldLair.Tests/Agents/ResumedSpecificationTests.cs`): a checkpoint holding v1, the run given v2:
   its first call hears the note, v2 and the constraints; a checkpoint holding v1, the run given v1: nothing; a
   checkpoint already holding v2 in a later resume message: nothing.

## Outcome

**The fix.** A plan run resumed from its conversation checkpoint carries on from the restored conversation, whose first
message holds the specification as it was when the task first ran. A resumed run is a new Kobold assigned the current
text, so its own check (`EnsureCurrentSpecificationAsync`) found no change, and the resume message said nothing: the
task carried on against the old specification. Now, when no user message of the restored conversation holds the
specification text the run was given, the resume message opens with a note that the specification changed while the
task was stopped, followed by the run's whole specification context, the constraints block with it
(`Kobold.SpecificationChangeNote`). A conversation that holds the current text (unchanged, or told on an earlier resume)
gets nothing. Reading the conversation rather than a stamp on the checkpoint covers checkpoints saved before this.

**Step 6, the mutation proof** (`ResumedSpecificationTests`, 3 tests), every mutation restored after:
- No note on resume: 1/3 failed — `A_run_resumed_after_the_specification_changed_is_told_with_the_current_one_and_its_constraints`.
- A note on every resume: 2/3 — `A_run_resumed_with_the_specification_unchanged_is_told_nothing_new`,
  `A_run_already_told_on_an_earlier_resume_is_not_told_again`.
- Only the first user message checked: 1/3 — the already-told test.
- The note without the constraints (the specification text alone): 1/3 — the changed-specification test.
- Every test failed under at least one mutation: no pure pin.

**Judgement calls.**
- The "changed specification file" of criterion 3 is the text the resumed run is assigned: Drake reads it from the file
  and hands it to the new Kobold; the Kobold's own file check is not involved in a resume.
- A specification text that is not inside the run's context verbatim (nothing to compare it with) gets no note rather
  than one on every resume.
- The whole context goes in the note, not a diff: the model then has one current version to work from.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked; ranked above TASK-303 because a resumed task building against an outdated specification is a silent wrong result on the default path, where TASK-303's lost batch escalations need parallel mode, off by default
- step 3 — verified: held. A resumed run is a new Kobold assigned the current specification, so `EnsureCurrentSpecificationAsync` finds no change; the restored conversation's first message carries the old text and the resume message says nothing about it
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (three criteria, test fixture across files)
- step 4 — layer: local
- step 5 — fix in Models/Agents/Kobold.cs; tests in DraCode.KoboldLair.Tests/Agents/ResumedSpecificationTests.cs; 3/3 targeted green
- step 6 — mutations: no note 1/3; always a note 2/3; first message only 1/3; note without constraints 1/3; fix-dependent = all three; contract pins = none; full suite 1621/1621
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
