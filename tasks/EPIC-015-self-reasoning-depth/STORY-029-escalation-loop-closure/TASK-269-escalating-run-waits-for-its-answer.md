---
id: TASK-269
parent: STORY-029
feature: null
status: done
priority: P1
assignee: agent
created: 2026-12-12
depends-on: []
blocks: [TASK-260]
findings: []
pr: null
github-issue: null
jira-key: null
---

# An escalating run waits for its answer

## Context

Found in the TASK-260 live run (2026-12-12, `proposal-260`): a Kobold escalated WrongApproach at its first step and
went on working while the planner revised its plan (~80 s). Step 4 of 9 finished meanwhile, so Drake dropped the
revision ("a step finished while its plan was being revised", TASK-267's guard), and the Kobold built all nine steps on
the plan it had called wrong. Because a running Kobold keeps going, its own WrongApproach escalation was almost always
dropped, and with plan approval on no proposal card was ever raised (why TASK-260 never ran live).

**Grilled 2026-12-12:**
- **How to wait:** the run stops at its next turn boundary (its conversation saved, as for a question), and the task
  is held from the work picker until the escalation is settled; the next run resumes its checkpoint and hears what
  changed. No Kobold slot sits idle.
- **Which kinds:** every escalation handled for a task with a run, not only WrongApproach.
- **On failure** (the planner returns no plan, Wyvern's answer is unusable, the handler throws): the task goes to a
  person on the escalation card (TASK-020), saying the automatic answer failed and why.
- **The drop rule** (TASK-267) stays for runs that are not held.

## Acceptance criteria

- [x] An escalation on a task with a run holds the task: the run stops at its next turn boundary, and the escalation
      is handled only after the run ended (or after a wait limit, when the run is cancelled).
- [x] The held task is skipped by the work picker, the monitors and orphan recovery, and its run's end writes nothing
      over it.
- [x] A revision applied to a held task is saved, the task goes back to Unassigned, and its next run hears the note.
- [x] With plan approval on, a held task's revision parks it on the proposal card.
- [x] A failed revision, or an unusable refinement answer, parks the task on the escalation card with the reason.
- [x] A refinement answered "no change" with a reason, and the drop cases, release the task to run on.
- [x] Tests, mutations, the suite; a live run in which a Kobold's WrongApproach escalation is revised (or proposed)
      instead of dropped.

## Implementation plan

1. `Drake`: `_held` (task id → escalation id). `IsTaskParked` is true while held, so the Kobold stops at its turn
   boundary (`WaitsOnPerson`), and the picker, monitors, orphan recovery and the run's end leave it alone.
2. `Kobold.OnEscalation`: hold the task before the handler starts (no further turn starts on the old plan).
3. `HandleEscalationAsync`: with no disposition and a run (or a hold), hold, then wait for the run to end
   (`RunStopWait`, 5 min, then `CancelRun`); handle it on the saved plan; release: unhold, and a task neither parked
   nor finished goes back to Unassigned.
4. Failure to a person: a WrongApproach revision returning no plan, a refinement whose answer was unusable
   (`WyvernRefinementResult.Problem`), or an exception: `TryRouteToHumanAsync(…, HumanDecisionRequired)` with the
   reason in the alert's summary.
5. Orphan recovery skips a held task (found live, below).
6. Tests first, in `ProposalApprovalTests` (its fixture has the planner, Wyvern and the decision store).

## Notes

- `KoboldPlannerAgent.RevisePlanAsync` now returns null when the planner gave no plan (it handed the unchanged copy
  back, so Drake read "no revision" as a revision); TASK-260's re-proposal already treated it so.
- Tests: 11 in `ProposalApprovalTests` (the hold and the wait, the wait limit, the proposal card, the planner giving no
  plan, an error, an unusable refinement, a reasoned no change, a second escalation absorbed, a disposition neither
  holding nor waiting, a task finished before its run stopped, a held task being no orphan). The escalation fixtures'
  fake runs now end when cancelled; five refinement tests moved from "the run carries on" to "the task runs on".
- Mutations: 14, all killed. Suite: .NET 1423/1423 before the orphan fix's test, then the affected classes.
- **Live (2026-12-12, scratch daemon, pi-zai, plan approval on):**
  - before the change (`proposal-260`): the WrongApproach escalation was dropped at step 4/9 and the Kobold built all
    nine steps on the plan it had called wrong;
  - after it (`proposal-260c`): the run stopped 0.2 s after the escalation, the planner revised the saved plan and the
    task parked on the proposal card. Found: Drake's orphan recovery reran the held task every 30 s (each run stopped
    at once, being held); fixed. After "Ask for another proposal" and then Apply, the task resumed its checkpoint at
    step 2 of the revised 11-step plan, hearing both answers.
