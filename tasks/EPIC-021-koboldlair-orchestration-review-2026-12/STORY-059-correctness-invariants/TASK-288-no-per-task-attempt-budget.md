---
id: TASK-288
parent: STORY-059
feature: null
status: todo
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

- [ ] A task carries one stored count of automatic attempts of any kind (rerun after an incomplete run, reopen, fix
      round, plan revision, refinement); a fix task finishing does not clear it
- [ ] At a configured limit the task goes to a person on a card that lists what was tried, or fails with a
      permanent error where no decision store exists; nothing more is filed or rerun automatically
- [ ] A split part cannot be split again without a person
- [ ] Before giving up on an incomplete run, the run is nudged once ("steps N..M are open; call a tool")
- [ ] Regression tests: each of the three loops ends within the limit

## Out of scope

- The budgets in money (`SpendPressure`, TASK-027), beyond not resetting them into silence
- Project verification's own cap, which exists

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-288` — leave empty until then._
