---
id: TASK-026
parent: STORY-029
feature: FEATURE-032
status: done
priority: P2
assignee: agent
created: 2026-05-29
depends-on: []
blocks: []
pr: 163
github-issue: null
jira-key: null
---

# Feed escalation resolution back into Kobold context

## Context

`Drake.HandleEscalationAsync` resolves escalations (revise plan / refine task / reset), but the Kobold resumes with no
record of what changed or why. The loop is open, so the Kobold can repeat the rejected approach. This task adds a
resolution note that Drake writes back, delivered into the Kobold's context. It reuses the resume channel from TASK-022.

**Grilled 2026-12-06.**

- **What exists to close.** Only plan revision (WrongApproach) changes anything today. Task refinement applies nothing
  (Wyvern returns an action fixed by the escalation type and a summary), and reassignment picks no new agent type,
  reuses the old plan and checkpoint, and both their task resets can be overwritten by the Kobold's status sync.
- **Scope.** This task builds the note and its channel and fully covers plan revision. The three defects are filed:
  - TASK-257: refinement applies nothing;
  - TASK-258: reassignment picks no new agent;
  - TASK-259: `KoboldLair:Reflection` never reaches the `reflect` tool.
  Those tasks add their own notes through this channel once they change something.
- **When a running Kobold hears it.** At its next turn, before the next model call, with the hooks' step tracking
  following the revised plan. A later run hears it in its first prompt, or once on resume (deduplicated by tag).
- **Flag.** `KoboldLair:Planning:ResolutionFeedback`, default **on** (changed from "default off until measured": a note
  costs one message, and an open loop costs repeated attempts).

## Acceptance criteria

- [x] ~~Each auto-resolve path produces a structured resolution payload~~ **Changed:** plan revision produces one:
      the escalation (type and summary), what changed (steps kept as done, the steps now remaining), and "do not retry
      X" naming the latest reflection's blocker (else the escalation's summary). Refinement and reassignment change
      nothing yet; TASK-257 and TASK-258 give them notes.
- [x] The note reaches the Kobold before its next model call: a running one at its next turn (`Kobold.PlanRevised`,
      drained in `RunHooks.OnIterationStartingAsync`); a later run in its first prompt or, on resume, those its
      restored conversation lacks
- [x] ~~Covers WrongApproach, NeedsSplit/TaskInfeasible/MissingDependency and WrongAgentType~~ **Changed:**
      WrongApproach here. The others are TASK-257 and TASK-258 (FEATURE-032 D3, D4).
- [x] When a person resolved a parked decision, their answer reaches the Kobold through the same channel: already
      done by TASK-022 (`Kobold.HumanAnswers`, FEATURE-032 D5)
- [x] Feature-flagged: `Planning:ResolutionFeedback`, **default on** (changed, see above)
- [x] ~~Test: the Kobold's next reflection references the revision~~ **Changed:** a model's wording cannot be tested
      without a model. The tests prove the note is the last thing in the next request, after a revision during the
      run; that the step reminders follow the revised plan; and that a fresh or resumed run hears it exactly once.

## Out of scope

- The independent evaluator: EPIC-011.
- Making refinement and reassignment work (TASK-257, TASK-258).

## Human test plan

- [x] Induce a `WrongApproach` escalation on a throwaway server **with a model**, let Drake revise, and confirm the
      resumed Kobold's next reflection acknowledges the revision rather than repeating the rejected step. Done live
      (2026-12-07): see "Live test" below.
- [ ] ~~Induce a `WrongAgentType` reset and confirm the replacement agent is briefed~~ Moved to TASK-258.

## Implementation plan

1. Store the notes on the plan:
   - `KoboldImplementationPlan.ResolutionNotes` (`ResolutionNote`: escalation id, text, time), stored with the plan's
     JSON;
   - `EscalationResolutionNote.ForRevision(alert, plan)` writes the text, tagged `[Escalation resolved — <id>]`.
2. Drake's WrongApproach route, after `ApplyRevision`, when `Drake.ResolutionFeedback` is on:
   - adds the note to the plan;
   - hands it to a live Kobold through `PlanRevised(note)`, which is called with or without a note so the hooks
     resync;
   - `DrakeFactory` sets the flag from `Planning:ResolutionFeedback`.
3. The Kobold:
   - `RunHooks` takes the revision at the next iteration start: the current step comes from the plan, and its
     iteration count starts again;
   - after the consistent length and the park/plan-done checks, it appends each queued note;
   - `WithHumanAnswers` puts the plan's notes ahead of a fresh prompt;
   - the checkpoint resume adds the notes whose tag the restored conversation lacks (`HoldsTag`, shared with the
     answers).
4. Tests: `EscalationResolutionFeedbackTests` (7) and `KoboldRunHooksTests` (+3).
5. Mutation checks: 10 mutations, all killed.

## Notes

- 2026-12-06: Full suite 1113/1113 (Release).
- Mutation checks, all killed:
  - the drain removed;
  - the resync removed;
  - the note not stored;
  - the note not queued;
  - the flag ignored;
  - a fresh prompt without notes;
  - resume repeating heard notes;
  - resume without notes;
  - the first blocker taken instead of the latest;
  - Skipped not counted as kept (survived at first; a test was added).
- Resyncing the step tracking runs with the flag off too. It fixes reminders that named the old plan's step after a
  revision during a run.
- A note queued while no run reads it is dropped from the queue's point of view. The plan keeps it, so the next run
  hears it.
- Status `done` after the live test.
## Live test (2026-12-07)

Run on a throwaway server (Testing environment, scratch database) with `pi-zai` (Z.AI's glm-5.3), its row copied
read-only from the real database with the user's approval. The projects had steered specifications, telling the agent
which escalation to raise at its first reflection.

- `steer-approach`'s Kobold escalated WrongApproach. The planner revised its plan, which was approved on TASK-255's card.
  The note was stored on the plan ("Drake handled your escalation (WrongApproach: …) by revising your plan … Your
  remaining steps are now: 1. Create count.py …"). The rerun worked the revised steps and did not escalate again.
