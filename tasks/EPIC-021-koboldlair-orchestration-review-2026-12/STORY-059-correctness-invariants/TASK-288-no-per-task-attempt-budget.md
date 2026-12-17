---
id: TASK-288
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P0
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-12, CR-13, CR-14]
pr: null
github-issue: null
jira-key: null
---

# A task can loop for ever through fix tasks, escalation revisions and reruns: nothing counts them together

## Context

Each loop on a task has its own counter or none, and several reset each other.

- **CR-12, fix-task rounds.** `Drake.ReopenFixedTasks` (`Drake.cs:3956`) sends a failed task back to Unassigned
  when its fix task is Done and clears `RetryCount` and `AcceptanceAttempts`. A fix "stands" only until done, so the
  next failure files another. Layer off with acceptance on: two reopens, fail, fix, rerun, again. Layer on, kind
  `failure`: five retries, fix, reset. Only project verification is capped (`Verification:MaxFixRounds`).
- **CR-13, escalation → revise / refine.** `Drake.cs:1004-1077` and `Drake.Refinement.cs` (about line 95): a
  WrongApproach revision or a Wyvern split/revise can repeat without limit, and a split part can split again
  (`tag-s1-s1`). Each refinement resets the spend baseline (`ResetSpendCountAsync`), which also quiets the
  spend-pressure check. Only reassignment is capped (`MaxReassignments`).
- **CR-14, incomplete runs.** A run that ends with steps open (a text-only reply, an empty reply) leaves the
  Kobold Working (`Kobold.cs:1345`); orphan recovery resets the task to Unassigned with no counter
  (`Drake.cs:4464-4470`), and the monitor's no-progress clock restarts with each run. The path is confirmed; that no
  cap exists anywhere is what the review found by not finding one.

## Acceptance criteria

- [x] A task carries one stored count of automatic attempts of any kind (rerun after an incomplete run, reopen, fix
      round, plan revision, refinement); a fix task finishing does not clear it
- [x] At a configured limit the task goes to a person on a card that lists what was tried, or fails with a
      permanent error where no decision store exists; nothing more is filed or rerun automatically
- [x] A split part cannot be split again without a person
- [x] Before giving up on an incomplete run, the run is nudged once ("steps N..M are open; call a tool")
- [x] Regression tests: each of the three loops ends within the limit

## Out of scope

- The budgets in money (`SpendPressure`, TASK-027), beyond not resetting them into silence
- Project verification's own cap, which exists

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `TaskRecord.AutomaticAttempts` and `AttemptHistory` (what each attempt was), stored in the tracker JSON and the
   `tasks` table (`TaskEntity`, `EntityMapper`); `Verification:MaxAutomaticAttempts` (default 8) on
   `VerificationConfiguration`, read by Drake through `Acceptance`.
2. `Drake.Attempts.cs`: `AttemptsLeft`, `CountAttempt`, `GiveUpAttemptsAsync` (parks on an escalation card with no
   escalation whose question lists the attempts; "Handle it automatically" fails the task permanently with no fix task,
   any other answer clears the count, is recorded for the agent and resumes; no decision store fails it permanently).
3. Count, and give up at the limit, at: orphan recovery's reset (`RecoverOrphanedTasksAsync`), the fix round
   (`ReopenFixedTasks`, which no longer clears the count; the give-up runs from the async reload), the acceptance
   reopen (`ReopenOrEscalateAsync`, checked first; its revision counts), a WrongApproach revision applied and a
   refinement applied (`ResetRefinedTaskAsync`), both checked before the model is asked.
4. `RefineEscalatedTaskAsync`: a split proposed for a split part (`-sN` tag) goes to a person.
5. `Kobold`: a plan run whose model ended its turn with steps open is continued once with "steps N..M are open; call a
   tool" before the verdict (both plan paths).
6. Tests: each loop ends at the limit (fix rounds, revisions, orphan reruns), the split part, the nudge, the card
   answers.

## Outcome

**What was broken.** Each automatic loop on a task had its own counter or none, so a task could be tried for ever: a
fix task finishing cleared the retries and reopens, plan revisions and Wyvern refinements were never counted (and a split
part could split again), and orphan recovery reran an unfinished task with no count. Now one stored count,
`TaskRecord.AutomaticAttempts` with `AttemptHistory`, takes every rerun after an unfinished run, acceptance reopen, fix
round, plan revision and refinement; nothing automatic clears it. At `Verification:MaxAutomaticAttempts` (8) the next
attempt is not made: the task waits on a card listing what was tried (instructions clear the count and rerun it,
"Handle it automatically" fails it for good), or, with no decision store, fails with a permanent error for which recovery
files no fix task. A split part is not split again without a person, and a plan run whose turn ended with steps open is
nudged once (`Kobold.OpenStepsNudge`) before it ends unfinished.

**Proof the guard can fail (step 6).** With the limit switched off (`AttemptsLeft` always true, `CountAttempt` a no-op),
the split-part guard off and the nudge off behind the same names, 12 of 12 `AttemptBudgetTests` failed. Fix-dependent:
`Fix_rounds_end_at_the_limit_on_a_card_and_a_finished_fix_does_not_clear_the_count`,
`Without_a_decision_store_the_task_fails_for_good_and_recovery_files_no_fix_for_it`,
`Reruns_of_an_unfinished_task_end_at_the_limit`, `Refinements_count_and_at_the_limit_go_to_a_person_before_Wyvern_is_asked`,
`A_plan_revision_past_the_limit_goes_to_a_person`, `A_split_part_is_not_split_again_without_a_person`,
`Instructions_on_the_card_clear_the_count_and_run_the_task_again`, `Handle_it_automatically_on_the_card_fails_the_task_for_good`,
`A_turn_ending_with_steps_open_is_nudged_once_and_the_run_can_finish`,
`A_model_that_only_talks_is_nudged_once_then_the_run_ends_unfinished`, `The_basic_plan_path_is_nudged_too`.
`A_task_that_is_no_split_part_still_splits` failed only on its count assertion: its split assertion is a contract pin,
not evidence. Three `KoboldRunHooksTests` counted model requests exactly and now count the nudge (an intended change).
Full suite 1562/1562.

**Judgement calls.**
- One budget across kinds rather than a cap per loop: per-loop caps already existed and reset each other, which is the
  defect. The kinds' own caps (`MaxAcceptanceReopens`, `MaxReassignments`, recovery's five retries) stay inside it.
- Transient-error retries by `FailureRecoveryJob` and reassignment to another agent type are not counted: both are
  capped on their own, and the criteria do not name them.
- The card is an escalation card with no escalation behind it, so the web dock and Warden answer it unchanged; the
  stricter option, a new decision source, would have needed a client change for the same two answers.
- A person's "Handle it automatically" on an ordinary escalation past the limit also lands on this card: the person
  is asked once more rather than the budget being passed silently.
- The nudge gets the run's iteration budget again, once; a tighter budget would need Birko to report iterations used.
- A person's rejection on a review card reopens without counting: the person decided.

**Flagged, not fixed.** The store fallback that answers a decision no Drake holds answers a budget card generically →
TASK-317 (P3).

## Progress log

- step 2 — picked; ranked above TASK-283 because an unbounded automatic loop (spend with no ceiling, the task never settling) outranks a step marked complete wrongly on key 1, and it is the only P0 left
- step 3 — verified: held. `ReopenFixedTasks` clears `RetryCount`/`AcceptanceAttempts`; revisions and refinements have no count; orphan recovery resets with no count
- step 3b — planned in place (--no-grill): many files, 5 criteria
- step 4 — layer: local
- step 5 — fix in Drake.Attempts.cs (new), Drake.cs, Drake.Refinement.cs, Kobold.cs, TaskRecord/TaskEntity/EntityMapper, VerificationConfiguration, ErrorClassifier, FailureRecoveryJob; tests in AttemptBudgetTests.cs (+3 request counts in KoboldRunHooksTests); suite 1562/1562 green
- step 6 — fix switched off: 12/12 failed; fix-dependent = 11 named in Outcome; contract pin = A_task_that_is_no_split_part_still_splits (its split half)
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
