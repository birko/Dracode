---
id: TASK-337
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [CR-42]
pr: null
github-issue: null
jira-key: null
---

# Drake acceptance gate: the acceptance check, its checkers, reopen, review and fix tasks in a class of their own

## Context

Filed by TASK-310, which took the first two seams the review named for `Drake.cs` (CR-42): `TaskStateStore` (task
state) and `TaskCompletionPipeline` (a finished run to Done), each a class with its own tests. Following them, the class
is built over the Drake and reads its state through it; the fields it reads were widened from private to internal.
Take the remaining seams in this order: TASK-337, TASK-338, TASK-339, TASK-340, TASK-341.

`PassesAcceptanceAsync`, `WithCheckersAsync`, `ParkForReviewAsync`, `ReopenOrEscalateAsync`, `EscalateAcceptanceAsync`,
`FailAcceptanceAsync`, `ApplyReviewAsync`, `FileAdvisoryFindingsAsync`, `FileFixTaskAsync`, `ReopenFixedTasksAsync` and
`FixImpact`. `TaskCompletionPipeline` calls into it, so it comes first: the pipeline then calls a class, not the Drake.

## Acceptance criteria

- [x] An `AcceptanceGate` class owns the check, the checkers, reopen and review, and the fix tasks with their caps, with
      its own tests; `Drake` and `TaskCompletionPipeline` delegate to it
- [x] No behaviour change: the existing suite passes unchanged
- [x] CLAUDE.md names the new class where it names the `Drake` methods that moved

## Out of scope

- The other seams of CR-42 (each its own task)

## Outcome

`Orchestrators/AcceptanceGate.cs` (internal, built over the Drake like `TaskCompletionPipeline`) now holds the acceptance
check and its checkers, the review card's answer, the reopen and its escalation past `MaxAcceptanceReopens`, the advisory
findings' fix task, and the fix tasks with their rounds and ranking. The twelve methods moved verbatim; only the Drake
members they read gained a `_drake.` prefix (static ones `Drake.`), and `CommitTaskCompletionAsync` /
`ReleaseFinishedKobold` are called on the pipeline itself. `TaskCompletionPipeline` calls `_drake._gate` directly.
Drake keeps one-line wrappers where others call it: `FileFixTaskAsync` (both overloads, public, used by the recovery job
and the reasoning monitor), `ReopenFixedTasksAsync`, `ReopenFixedTasks`, `FixImpact`, `ApplyReviewAsync`,
`ReopenAdvice`, and `AdvisoryFixKind` as an alias of the gate's. `Drake.cs` went from 4,650 to 4,250 lines.

- **No behaviour change:** with the move made and before any new test, the existing suite passed unchanged, 1819/1819.
  Full suite with the new tests: 1829/1829; the solution builds.
- **`AcceptanceGateTests` (10), on the class directly.** Seven mutations of `AcceptanceGate.cs`, run against
  `AcceptanceGateTests`, `TaskAcceptanceGateTests`, `FixTaskTests` and `AttemptBudgetTests` (74 tests). Each failed 1
  to 3 of the 74, and each was caught by a new test:
  - a person's note no longer reopening past the limit (2 failed): `A_persons_note_reopens_the_task_past_the_limit_and_counts_no_automatic_attempt`;
  - a reopen counting no automatic attempt (1): `A_broken_promise_reopens_the_task_with_the_finding_named_as_one_automatic_attempt`;
  - a standing fix filed again (2): `A_fix_task_stands_once_per_task_and_kind_and_an_advisory_one_names_the_task_it_tidies`;
  - fix impact counting only direct waiters (1): `A_fix_tasks_impact_is_how_many_tasks_wait_on_the_task_it_fixes_directly_or_through_others`;
  - a missing export's fix not Critical (2): `Past_the_reopen_limit_with_no_person_to_ask_the_task_fails_with_a_critical_acceptance_fix_task`;
  - a review answer applied to a task no longer parked (1): `An_approved_review_marks_the_parked_task_done_and_a_task_no_longer_parked_is_left_alone`;
  - a spent task rerun by the fix rounds (3): `The_fix_rounds_rerun_a_task_whose_fix_is_done_and_hand_back_one_with_no_attempts_left`.
  Contract pins, not evidence of these mutations: `A_task_that_kept_its_promises_passes_and_its_caller_writes_Done`,
  `An_automatic_reopen_with_no_attempts_left_waits_on_a_person_and_is_not_reopened`,
  `A_rejected_review_reopens_the_task_with_the_persons_note`.
- **Judgement calls.** Drake members the gate reads were widened from private to internal (`_acceptanceService`,
  `LifecycleOn`, `_pendingDecisions`, `_completion`, `AcceptanceReopenSummary`, `PublishStatusChange`,
  `ParseDependenciesFromDescription`, `LeadingToken`, `DependsOnClause`, `TaskToken`, and in `Drake.Attempts.cs`
  `AttemptsLeft`, `CountAttempt`, `GiveUpAttemptsAsync`), as TASK-310 did. The stricter option, an interface the gate
  is given in place of the Drake, was not taken: those members belong to the seams still to come (attempts, parking,
  escalation), and an interface now would be redrawn by each of TASK-338 – TASK-341. The tag helpers (`TaskToken`,
  `LeadingToken`, `DependsOnClause`) stay on Drake because refinement and proposals use them too.
- **Flagged, not fixed:** nothing new; TASK-338 – TASK-341 remain, in order.

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-338 because TASK-338–341 each depend on the seam before them, and this one is first in that order
- step 3 — verified: held; the twelve methods and their callers are as the task names them (callers also in the recovery job, the reasoning monitor and four test classes)
- step 3b — not planned: the task names the methods to move and TASK-310's seam is the pattern; no unknowns
- step 4 — layer: local
- step 5 — AcceptanceGate.cs; Drake wrappers; pipeline calls the gate; tests in AcceptanceGateTests.cs; existing suite 1819/1819 before them, full suite 1829/1829
- step 6 — 7 mutations: each failed 1–3 of 74; fix-dependent and contract pins named in the Outcome
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
