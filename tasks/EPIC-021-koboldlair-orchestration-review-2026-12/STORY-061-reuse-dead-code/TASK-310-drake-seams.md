---
id: TASK-310
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-42]
pr: null
github-issue: null
jira-key: null
---

# Drake.cs is 5,167 lines: split it along its completion, acceptance, escalation, decision and state seams

## Context

`Orchestrators/Drake.cs` holds task completion, the acceptance gate and fix tasks, escalation routing, decision
parking, scheduling, task state (tracker, WAL, debounced save, reload) and worktrees. Four partial files
(`Drake.Hold.cs`, `.Refinement.cs`, `.Reassignment.cs`, `.Proposals.cs`) split the text, not the state: every part
still reaches every field. Several findings of this review are the same step done differently in two places
(TASK-286, TASK-292).

Seams the review named:

1. `TaskCompletionPipeline`: `SyncTaskFromKoboldAsync`, verification, handoff note, commit; used by the live run,
   orphan recovery and WAL replay alike.
2. `AcceptanceGate`: `PassesAcceptanceAsync`, the checkers, reopen and review, fix tasks and their caps.
3. `EscalationRouter`: `HandleEscalationAsync`, the settle, hold, refinement, reassignment and proposals.
4. `DecisionParking`: park, reconcile, expire, resolve, `AskHumanAsync`, overturns, answers on resume.
5. `TaskScheduler`: ready tasks, dependency resolution (the cross-area loads duplicated in
   `DrakeExecutionService`), the priority sort.
6. `TaskStateStore`: tracker, WAL, save and reload behind one lock; and a `WorktreeManager`.

## Acceptance criteria

- [x] At least seams 1 and 6 are classes of their own with their own tests; `Drake` delegates to them
- [x] No behaviour change: the existing suite passes unchanged
- [x] The remaining seams are either done or filed as their own tasks with the order to take them in
- [x] CLAUDE.md names the new classes where it names `Drake` methods that moved

## Out of scope

- Fixing the defects the seams expose: those are TASK-286, TASK-288 and TASK-292, best done first or alongside

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-310` — leave empty until then._
## Outcome

The two seams the acceptance asks for are now classes of their own with their own tests, and `Drake` delegates to
them. `Drake.cs` went from 5,397 lines (on main when picked) to 4,650.

- **`TaskStateStore`** (`Orchestrators/TaskStateStore.cs`, seam 6) holds the tracker, the WAL and its gate against a
  save's mark (TASK-293), and the debounced save. It also covers the closed flag (TASK-292), the empty-list guard
  (TASK-178), the reload that writes a waiting save first, the landed-commit entry and the WAL replay after a crash
  (TASK-286). Drake's `UpdateTaskWithWalAsync`, `WriteTaskFileAsync`, `SaveTasksToFile`, `FlushAndCloseAsync` and
  `CloseWithoutSavingAsync` are one-line calls to it. Its WAL replay (`RecoverFromWalAsync`) and save loop
  (`ProcessSaveQueueAsync`) moved whole, and six state fields left Drake. The store takes plain values (the tracker,
  the path, a logger, the after-save hook), so it is tested without a Drake.
- **`TaskCompletionPipeline`** (`Orchestrators/TaskCompletionPipeline.cs`, seam 1) takes a finished run to Done:
  - the sync, one at a time per task (the gates moved with it);
  - Wyrm's verification steps;
  - the acceptance check;
  - the events, the circuit breaker and the checkpoint clean-up;
  - the handoff note and the commit;
  - orphan recovery's completion.

  Ten methods moved as they were. Drake keeps one-line `SyncTaskFromKoboldAsync`, `CommitTaskCompletionAsync`,
  `CompleteOrphanedTaskAsync` and `ReleaseFinishedKobold`. The static verification helpers stay on Drake, where
  callers and tests name them.
- **No behaviour change.** With only Drake's state moved into the store, the existing suite passed unchanged,
  1803/1803.
- **The other seams** are filed in the order to take them, each depending on the one before:
  - TASK-337, acceptance gate (first, since the pipeline calls into it);
  - TASK-338, decision parking;
  - TASK-339, escalation router;
  - TASK-340, task scheduler;
  - TASK-341, worktree manager.
- **CLAUDE.md** names both classes in the task-state bullet and in the empty-list rule.

**Tests.**
- `TaskStateStoreTests`, 10 cases: logged first, cleared by a save; error and Done; coalesced saves; closed; flush;
  empty list; reload; three replays.
- `TaskCompletionPipelineTests`, 6 cases: Done saved at once; Failed with its error; synced twice; concurrent syncs; a
  settled run; a parked task.

**Proof that the tests can fail.** Seven mutations against the 39 state and completion tests (these 16, plus
`CompletionPathTests`, `TaskStateOrderTests`, `TaskReloadTests` and `DrakeClassifiedFailureTests`), each reverted and
checked with `cmp`:

| Mutation | Failed of 39 | Tests that failed |
|---|---|---|
| Store: a change not logged | 4 | the logged-first case and the three replays |
| Store: a closed store still writes | 4 | the closed and flush cases, plus `TaskReloadTests`' two close tests |
| Store: reload skips the waiting save | 2 | the reload case, plus `TaskReloadTests.A_change_waiting_in_the_save_debounce_survives_a_reload` |
| Store: landed commit ignored | 2 | the landed case, plus `CompletionPathTests.A_done_whose_commit_landed_before_the_crash_stays_done_with_its_commit` |
| Pipeline: no gate (wait and release removed; three runs, each the same) | 2 | `Concurrent_syncs_of_one_run_take_the_Done_path_once`, plus `TaskReloadTests.Two_syncs_of_one_finished_Kobold_run_its_verification_once` |
| Pipeline: a settled run writes | 1 | `A_run_Drake_took_the_task_from_writes_nothing` |
| Pipeline: terminal save debounced | 4 | the four cases reading the file or the save count at once |

My first no-gate mutation removed only the wait. Its release then threw, and that failed 9 tests for the wrong
reason, so it was redone as above. The remaining cases are contract pins on moved code. Suite: 1819/1819.

**Judgement calls.**
- **The pipeline is built over the Drake.** It reads the Drake's state through it, as the review's own plan for these
  seams does, rather than taking every collaborator as a parameter. It runs through acceptance, escalation, worktrees
  and the plan service, which are three more seams still to come. To allow that, 21 Drake fields and members it reads
  were widened from private to internal; they keep their names.
- **The store owns its state outright.** It is the one seam whose state could leave Drake without touching the others.
- **The defects in scope stay as they were.** TASK-286, TASK-288 and TASK-292 are done, and this task changes no
  behaviour.

## Progress log

- step 2 — picked; the only task left in the pool (P2, refactor)
- step 3 — verified: held (Drake.cs 5,397 lines; the partial files split the text, not the state)
- step 3b — not planned in the file: the task names the seams; the plan was seams 1 and 6 as classes, the others filed in order
- step 4 — layer: local
- step 5 — TaskStateStore.cs and TaskCompletionPipeline.cs; Drake delegates; tests in TaskStateStoreTests (10) and TaskCompletionPipelineTests (6); TASK-337–341 filed; CLAUDE.md; suite 1819/1819 (1803/1803 with Drake on the store before the new tests)
- step 6 — 7 mutations, 1 to 4 of 39 failed each; fix-dependent = the tests named in the Outcome; contract pins = the other cases
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
