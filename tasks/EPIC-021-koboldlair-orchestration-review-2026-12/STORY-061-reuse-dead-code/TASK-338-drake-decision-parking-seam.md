---
id: TASK-338
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: [TASK-337]
blocks: []
findings: [CR-42]
pr: null
github-issue: null
jira-key: null
---

# Drake decision parking: park, reconcile, expire, resolve and ask in a class of their own

## Context

Filed by TASK-310, which took the first two seams the review named for `Drake.cs` (CR-42): `TaskStateStore` (task
state) and `TaskCompletionPipeline` (a finished run to Done), each a class with its own tests. Following them, the class
is built over the Drake and reads its state through it; the fields it reads were widened from private to internal.
Take the remaining seams in this order: TASK-337, TASK-338, TASK-339, TASK-340, TASK-341.

`ParkTaskAsync`, `ReconcilePendingDecisionsAsync`, `ExpirePendingDecisionsAsync`, `ResolvePendingDecisionAsync`,
`AskHumanAsync`, `ApplyOverturnAsync` and its plan revision, `LoadHumanAnswersAsync`, `UnparkAsync` and the decision
callbacks. The escalation router (TASK-339) parks through it.

## Acceptance criteria

- [x] A `DecisionParking` class owns parking a task on a decision, reconciling with the store, expiry, resolution,
      `ask_human` and overturns, with its own tests; `Drake` delegates to it
- [x] No behaviour change: the existing suite passes unchanged
- [x] CLAUDE.md names the new class where it names the `Drake` methods that moved

## Out of scope

- The other seams of CR-42 (each its own task)

## Outcome

`Orchestrators/DecisionParking.cs` (internal, built over the Drake like `TaskCompletionPipeline` and `AcceptanceGate`)
now holds:
- parking a task on a stored decision, with the lock that keeps two escalations from both parking it;
- the reconcile with the store and the expiry of decisions past their timeout;
- resolving a person's answer, including reviews, proposals and budget cards;
- `ask_human` up the question chain;
- an overturned agent answer and its plan revision;
- the answers a task hears on resume, its own and its dependencies';
- unparking and the decision cards' callbacks.

The methods moved verbatim from twelve spans of `Drake.cs`. Two doc comments sat on the wrong member (`AskHumanAsync`'s
above the `QuestionChain` property, `LoadHumanAnswersAsync`'s above `CombinedConstraints`), and each now sits on its
own method. Drake keeps its public methods as one-line wrappers, and the tests call them heavily: `ParkTaskAsync`,
`ReconcilePendingDecisionsAsync`, `ExpirePendingDecisionsAsync`, `ResolvePendingDecisionAsync`, `AskHumanAsync`,
`ApplyOverturnAsync` and `LoadHumanAnswersAsync`. Private wrappers remain for the calls from `Drake.Proposals.cs` and
`Drake.Attempts.cs`. `TryRouteToHumanAsync` stays on Drake, because the escalation router (TASK-339) parks through it.
`Drake.cs` went from 4,250 to 3,734 lines.

- **No behaviour change:** with the move made and before any new test, the existing suite passed unchanged, 1829/1829.
  Full suite with the new tests: 1839/1839; the solution builds.
- **`DecisionParkingTests` (10), on the class directly.** 12 mutations of `DecisionParking.cs` were run against it and
  `ParkedTaskDrakeTests`, `EscalationToHumanTests`, `AskHumanChainTests`, `DependentTaskAnswersTests` and
  `AgentAnswerReviewTests` (71 tests). 11 failed 1 to 26 of the 71, each caught by a new test:
  - a question cancelling the run (2): `Asking_keeps_to_the_projects_policy_and_its_question_cap_and_parks_without_cancelling_the_run`;
  - a task parked twice (3): `Parking_stores_the_decision_first_parks_the_task_and_raises_its_card_once`;
  - the decision stored under the caller's project (26): the same, among others;
  - a review not parked in verify (1): `A_review_parks_in_verify_and_with_no_store_nothing_is_parked`;
  - an expired decision leaving the task parked (3): `A_decision_past_its_timeout_times_out_unparks_the_task_and_says_so`;
  - any answer accepted (2): `An_answer_must_fit_its_question_is_recorded_once_and_returns_the_task_to_the_queue`;
  - the question cap off by one (2): the asking test above;
  - no answers inherited (4): `A_task_hears_its_own_answers_and_what_a_person_told_the_tasks_it_depends_on`;
  - an overturn not reopening (2): `An_overturned_answer_reopens_a_finished_task_and_one_this_area_does_not_hold_is_refused`;
  - the reconcile keeping a stale park (2): `Reconciling_parks_a_task_the_store_says_waits_and_returns_one_with_no_open_decision`;
  - unparking any task (1): `Unparking_returns_only_a_parked_task_to_the_queue`.

  **One mutation survived:** dropping the guard that skips a decision another writer resolved between `GetExpiredAsync`
  and `ResolveAsync`. The store's expired list holds only unresolved decisions, so a sequential test never reaches the
  guard; it covers a concurrent answer or a second Drake. The "it expires once" assertion pins the store's filter, not
  the guard. **Contract pin**, not evidence of any mutation: `A_decision_of_another_area_is_not_found_by_this_one`.
- **Judgement calls.** As in TASK-310 and TASK-337, the Drake members the class reads were widened from private to
  internal: `_onDecisionRequired`, `_onDecisionResolved`, `_askHumanPolicy`, `_projectRepository`, `_runCancellations`,
  `TaskLabel`, `LoadTasksFromOtherAreas`, `AnswerAttemptBudgetAsync`, `AnswerProposalAsync`, `ApplyProposalAsync` and
  `ApplyChosenAgentTypeAsync`. An interface was not taken, for the reason TASK-337 gives. The callback fields stay on
  Drake because its constructor sets them. `TaskLabel` and `LoadTasksFromOtherAreas` stay because the dependency
  context uses them too.
- **Flagged, not fixed:** nothing new; TASK-339 – TASK-341 remain, in order.

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-339 because TASK-339–341 each depend on the seam before them (TASK-337 is merged), and this one is next
- step 3 — verified: held; the methods are as the task names them, spread over twelve spans of Drake.cs; two doc comments sat on the wrong members
- step 3b — not planned: the task names the methods to move and the TASK-310/337 seam is the pattern; no unknowns
- step 4 — layer: local
- step 5 — DecisionParking.cs; Drake wrappers; tests in DecisionParkingTests.cs; existing suite 1829/1829 before them, full suite 1839/1839
- step 6 — 12 mutations: 11 failed 1–26 of 71, 1 survived (the concurrent-expiry guard, unreachable sequentially); named in the Outcome
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
