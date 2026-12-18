---
id: TASK-317
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-17
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# A budget card answered with no Drake holding its task reruns it without clearing its count

## Context

Spawned from TASK-288. A task that used its automatic attempts waits on a budget card (`Drake.IsAttemptBudgetCard`), and
its Drake answers it (`Drake.AnswerAttemptBudgetAsync`): instructions clear `AutomaticAttempts` and rerun it, "Handle it
automatically" fails it for good. When no Drake holds the task, `DrakeFactory`'s store fallback answers the decision
generically: it reopens the task in its file without clearing the count (so the next attempt goes straight back to a
card) and reads "Handle it automatically" as an ordinary escalation answer. Since TASK-287 an area with a parked task
keeps its Drake, so this is not reached in practice; a removed or reset Drake could reach it.

## Acceptance criteria

- [x] The store fallback answers a budget card as its Drake would: instructions clear the count and rerun the task,
      "Handle it automatically" fails it with `ErrorClassifier.AttemptsSpentPrefix`
- [x] A regression test answers a budget card through the fallback

## Out of scope

- The budget itself (TASK-288)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. The fallback (`DrakeFactory.ResolveAnswerAsync` with no live Drake) only stores the answer; the task's Drake applies it
   in `ReconcilePendingDecisionsAsync` when it next starts. There an answered budget card
   (`Drake.IsAttemptBudgetCard`) goes through `AnswerAttemptBudgetAsync`, as the live path does: instructions clear the
   count and rerun the task, "Handle it automatically" fails it with `ErrorClassifier.AttemptsSpentPrefix`.
2. Tests: a real budget card (the fix-round loop), answered in the store with no Drake, then the reconcile: with
   instructions the task is Unassigned with its count cleared; with "Handle it automatically" it fails for good.

## Outcome

**The fix.** A budget card (TASK-288) answered with no Drake holding its task is only stored by `DrakeFactory`'s
fallback; the task's Drake applies the answer in `ReconcilePendingDecisionsAsync` when it next starts. That reconcile
unparked any answered decision generically: instructions reran the task without clearing `AutomaticAttempts`, so its next
attempt went straight back to a card, and "Handle it automatically" (a budget card has no escalation to route) also just
reran it. The reconcile now sends an answered budget card through `AnswerAttemptBudgetAsync`, as a live Drake does:
instructions clear the count and its retries and rerun the task; "Handle it automatically" fails it with
`ErrorClassifier.AttemptsSpentPrefix`, permanent.

**Step 6, the mutation proof** (`BudgetCardFallbackTests`, 2 tests): the new reconcile branch removed: 2/2 failed —
`Instructions_given_with_no_Drake_clear_the_count_and_rerun_the_task_when_its_Drake_starts` (count still at the limit)
and `Handle_it_automatically_given_with_no_Drake_fails_the_task_for_good_when_its_Drake_starts` (rerun, not failed).
`AttemptBudgetTests` (TASK-288) green.

**Judgement calls.**
- The tests answer the card in the store directly, which is all the fallback does, rather than through a
  `DrakeFactory` with no Drake: the behaviour under test is the reconcile.
- Built and tested against Birko.Framework's last commit (`a766336e`, exported to the scratchpad through `BIRKO_SRC`):
  the Birko working tree held another session's uncompiling TASK-1100 edits at the time. This change touches no Birko
  code.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked (the user asked for 317, 323 and 326, 2026-12-18); taken first as the one defect of the three
- step 3 — verified: held. The store fallback resolves the decision only, and the reconcile unparks any answered decision generically: it runs `RunAutomaticRouteAsync` for "Handle it automatically" (a budget card has no escalation, so nothing) and `UnparkAsync`, never clearing `AutomaticAttempts`
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (two criteria; the fix's place needed finding)
- step 4 — layer: local
- step 5 — fix in Orchestrators/Drake.cs; tests in DraCode.KoboldLair.Tests/Services/BudgetCardFallbackTests.cs; 2/2 targeted green, AttemptBudgetTests green
- step 6 — mutation: the reconcile branch removed 2/2 failed; fix-dependent = both; contract pins = none; full suite 1673/1673 (against Birko a766336e)
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
