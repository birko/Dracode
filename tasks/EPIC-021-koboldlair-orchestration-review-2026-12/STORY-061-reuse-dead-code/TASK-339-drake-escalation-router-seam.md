---
id: TASK-339
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: [TASK-338]
blocks: []
findings: [CR-42]
pr: null
github-issue: null
jira-key: null
---

# Drake escalation router: the settle, hold, refinement, reassignment and proposals of an escalation in a class of their own

## Context

Filed by TASK-310, which took the first two seams the review named for `Drake.cs` (CR-42): `TaskStateStore` (task
state) and `TaskCompletionPipeline` (a finished run to Done), each a class with its own tests. Following them, the class
is built over the Drake and reads its state through it; the fields it reads were widened from private to internal.
Take the remaining seams in this order: TASK-337, TASK-338, TASK-339, TASK-340, TASK-341.

`HandleEscalationAsync`, `SettleEscalationAsync`, `TryRouteToHumanAsync`, `RunAutomaticRouteAsync` and the partial
files `Drake.Hold.cs`, `Drake.Refinement.cs`, `Drake.Reassignment.cs`, `Drake.Proposals.cs` and `Drake.Attempts.cs`,
which split the text and not the state.

## Acceptance criteria

- [x] An `EscalationRouter` class owns the route of an escalation (hold, revise, refine, reassign, propose, the
      attempt budget), with its own tests; the partial files' code moves into it or beside it
- [x] No behaviour change: the existing suite passes unchanged
- [x] CLAUDE.md names the new class where it names the `Drake` methods that moved

## Out of scope

- The other seams of CR-42 (each its own task)

## Outcome

`EscalationRouter` (internal, built over the Drake like the earlier seams) owns the route of an escalation.

- **Its core is in `Orchestrators/EscalationRouter.cs`:** `HandleEscalationAsync`, `SettleEscalationAsync`,
  `TryRouteToHumanAsync` and their helpers.
- **The five partial files became its parts.** They split Drake's text, not its state. Each was moved with `git mv`
  so its history follows it:
  - `Drake.Hold.cs` became `EscalationRouter.Hold.cs`;
  - `.Refinement.cs`, `.Reassignment.cs`, `.Proposals.cs` and `.Attempts.cs` were renamed the same way.
  The hold and the proposals' re-proposing set are the router's own state now.
- **`RunAutomaticRouteAsync` already moved** into `DecisionParking` with TASK-338, which is its only caller.
- **Stays on Drake:**
  - `HandleEscalationAsync`, as a wrapper;
  - the settings the factory and the tests set: `RunStopWait`, `ProposalPolicy`;
  - the public constants: `MaxReassignments`, `AttemptHistoryKept`, `AttemptBudgetMarker`, and the static
    `IsAttemptBudgetCard`;
  - `_settledKobolds` and `TakeTaskFromItsKobolds`, which the completion pipeline and `CancelTaskAsync` share;
  - `AcceptanceReopenSummary` and `ShortWorkerId`;
  - wrappers for `IsHeld`, `HoldForEscalation`, `AttemptsLeft`, `CountAttempt` and `GiveUpAttemptsAsync`, which
    Drake's own orphan recovery and parking check use.
- **Callers:** `AcceptanceGate` and `DecisionParking` call the router directly.
- **The move was verbatim.** Every line before and after was compared with the prefixes stripped: the only additions
  are the class header, its constructor and Drake's wrappers. `HandleEscalationAsync`'s doc comment, which sat above
  `CopyOfPlan`, now sits on it.
- `Drake.cs` went from 3,734 to 3,484 lines, and the five partials (840 lines) are gone from Drake.

**Tests**

- **No behaviour change:** with the move made and before any new test, the existing suite passed unchanged,
  1839/1839. The full suite with the new tests passes 1849/1849, and the solution builds.
- **`EscalationRouterTests` (10), on the class directly.** 10 mutations of the router were run against it and
  `EscalationToHumanTests`, `AttemptBudgetTests`, `TaskRefinementTests`, `TaskReassignmentTests`,
  `ProposalApprovalTests`, `EscalationResolutionFeedbackTests` and `BudgetCardFallbackTests` (150 tests). Each failed
  1 to 10 of the 150, and each was caught by a new test:
  - an escalation on a Done task not dropped (1): `An_escalation_on_a_finished_task_is_dropped_and_nobody_hears_of_it`;
  - a second escalation on a held task not dropped (2): `A_second_escalation_while_one_holds_the_task_is_dropped`;
  - no wait for the run to stop (10) and the hold's release leaving the task (9):
    `A_held_task_is_settled_once_its_run_stops_and_then_returns_to_the_queue`;
  - a task held with no run (1): `Only_a_task_with_a_run_is_held_and_by_one_escalation_at_a_time`;
  - a parked task not absorbing a late escalation (1):
    `A_parked_task_absorbs_a_late_escalation_even_where_the_gate_would_route_it_automatically`;
  - the attempt budget not checked (3): `A_task_with_no_attempts_left_goes_to_a_person_before_any_model_is_asked`;
  - an acceptance reopen's revision counted as a reshape (1):
    `An_acceptance_reopens_revision_counts_no_second_attempt_and_its_budget_is_not_checked`;
  - the attempt history uncapped (1): `The_attempt_history_keeps_its_newest_entries`;
  - Dragon not notified (1): `Dragon_hears_how_an_automatic_escalation_ended`.

  Six of these failed only the new tests, so before this the existing suite did not cover those guards: the done drop,
  a hold with no run, the parked absorb, the reopen's reshape, the history cap and the notification.
- **The first run of the parked-absorb mutation survived.** The test then parked through the gate's person route,
  which reaches "absorbed" by another branch. The test added for it parks while the gate would route automatically.
- **Contract pin**, not evidence of any mutation: `The_gates_person_route_parks_the_task_and_a_late_escalation_is_absorbed`.

**Judgement calls**

- **Widened from private to internal** so the router can read them, as in TASK-310, TASK-337 and TASK-338:
  `_koboldFactory`, `_outputMarkdownPath`, `_plannerAgent`, `_verification`, `_onEscalationNotify`,
  `_dispositionPolicy`, `_wyvern`, `ResetSpendCountAsync`, `ShortWorkerId`, `TakeTaskFromItsKobolds`, `UnparkAsync`
  and `RaiseDecisionCallback`.
- **The parts stay separate files of one class**, rather than one file. That keeps each part's history, and the task
  allows "into it or beside it".

**Flagged, not fixed:** nothing new. TASK-340 and TASK-341 remain, in order.

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-340 because TASK-340–341 each depend on the seam before them (TASK-338 is merged), and this one is next
- step 3 — verified: held, with one change: RunAutomaticRouteAsync moved into DecisionParking with TASK-338, its only caller
- step 3b — not planned: the task names the methods and files to move and the earlier seams are the pattern; no unknowns
- step 4 — layer: local
- step 5 — EscalationRouter.cs and EscalationRouter.*.cs (git mv of the five partials); Drake wrappers; tests in EscalationRouterTests.cs; existing suite 1839/1839 before them, full suite 1849/1849
- step 6 — 10 mutations: each failed 1–10 of 150; the parked-absorb one survived the first run and gained a test; named in the Outcome
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
