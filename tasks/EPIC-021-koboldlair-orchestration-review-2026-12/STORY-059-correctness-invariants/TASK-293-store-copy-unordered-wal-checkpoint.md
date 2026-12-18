---
id: TASK-293
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-23, CR-24]
pr: null
github-issue: null
jira-key: null
---

# The task store's copy can land out of order, and a WAL checkpoint can drop an entry

## Context

Two low-impact gaps in how task state is persisted.

- **CR-23.** `TaskTracker.SyncToRepository` (`Models/Tasks/TaskTracker.cs`, about line 807) starts a `Task.Run`
  per change and swallows errors. Two quick updates can reach the store in the wrong order, so the REST views show
  an older status until the next change. The tracker and the file stay right (TASK-153: the store is a copy).
- **CR-24.** The WAL checkpoint (`Drake.cs:4207-4208`) deletes the log after a save; an entry appended between the
  save's snapshot and the delete is lost.

## Acceptance criteria

- [x] Changes to one task reach the store in the order they were made; a failed write is logged with the task id
- [x] A checkpoint keeps any entry appended after the snapshot it saved
- [x] A test for each

## Out of scope

- Making the store the source of truth for task state

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. **CR-24.** `TaskStateWal.MarkAsync()` returns the log's length under its write lock; `CheckpointAsync(mark)` deletes
   the log only up to the mark, keeping (rewriting whole, `AtomicText`) whatever was appended after it. In Drake, a
   `_walGate` makes `UpdateTaskWithWalAsync`'s append and its tracker update one step against the save's mark and
   snapshot: `WriteTaskFileAsync` takes the mark and writes the file inside the gate, then checkpoints to the mark.
   (The commit entry, appended after its in-memory change, needs no gate.)
2. **CR-23.** `TaskTracker.SyncToRepository` copies the record at the change and queues the write behind the tracker's
   previous one (one chain per tracker), so writes land in the order made; a failure is logged with the task id
   through a new `TaskTracker.Logger`, set where the repository is attached (`DrakeFactory`, `Wyvern`).
3. Tests: the WAL keeps an entry appended after the mark and drops those before; two quick changes reach a slow store
   in order, the store's copy being the state at each change; a failed write is logged with the task id.

## Outcome

**The fix.**
- **CR-24.** A save's WAL checkpoint deleted the whole log. An entry logged after the save took its snapshot (its
  change not in the file) was deleted with it, so a crash before the next save lost that change. The save now takes a
  mark of the log's length together with its snapshot (`TaskStateWal.MarkAsync`), and the checkpoint clears only what
  came before the mark, rewriting the rest whole. In Drake, a logged change (its entry, then its tracker update after
  an await) and a save's mark and snapshot exclude each other (`_walGate`), so no entry before a mark has its change
  missing from the snapshot.
- **CR-23.** Each change started its own `Task.Run` writing the live record to the task store, failures swallowed, so
  two quick changes could leave the older status stored. Now each change copies the record as it is and queues its
  write behind the tracker's earlier ones; a failed write is logged with the task id (`TaskTracker.Logger`, set where
  the store is attached) and the writes behind it still run.

**Step 6, the mutation proof** (`TaskStateOrderTests`, 6 tests), every mutation restored after:
- Checkpoint ignoring the mark (whole log deleted): 2/6 failed — `A_checkpoint_keeps_an_entry_appended_after_the_saves_mark`,
  `A_mark_taken_before_any_entry_keeps_every_later_one`.
- Writes unordered again (`Task.Run` per change, with the copy): 3/6 failed — `Two_quick_changes_reach_the_store_in_the_order_they_were_made`,
  `Each_write_carries_the_record_as_it_was_at_its_change`, and `A_failed_store_write_is_logged_with_the_task_id` (the
  last one only because the test then no longer waits for the write: a harness effect, not evidence).
- The live record instead of a copy: 1/6 — the record-as-it-was test.
- The failure not logged: 1/6 — the logging test.
- `A_checkpoint_with_nothing_after_the_mark_clears_the_log` passed under every mutation: a **contract pin, not
  evidence**.
- **Not proven by a test:** Drake's `_walGate`. Removing it changes no test; exercising it needs a Drake saving while a
  logged change is between its append and its update, and no test builds a Drake around its WAL. Its reasoning is in
  the code comments; the WAL half it relies on is proven above.

**Judgement calls.**
- The save holds the gate while it writes the task file (milliseconds), rather than copying the tracker under the gate
  and writing outside it: `SaveToFileAsync` takes its own snapshot, and splitting it would change the tracker's API for
  one caller.
- A kept entry whose change the save did hold is replayed after a crash to the same status: keeping too much is the
  safe side of the mark.
- The commit's WAL entry (TASK-286) is appended after its in-memory change, so it needs no gate.

**Flagged, not fixed.** The `_walGate` coverage gap above → TASK-310, whose seam 6 (`TaskStateStore`: the tracker, the WAL, save and reload behind one lock, with its own tests) is where that test can be written.

## Progress log

- step 2 — picked; ranked above TASK-316 because a WAL checkpoint can drop a status change that is in neither the file nor the log until the next save (data loss on a crash) where TASK-316 stalls an area (wrong result); CR-23 rides along (same task)
- step 3 — verified: both hold. CR-24: `UpdateTaskWithWalAsync` appends, then updates the tracker after an await; a save snapshotting in between and its checkpoint deleting the whole log drop the entry. CR-23: one `Task.Run` per change on the live record, unordered, failures swallowed
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (several files, three criteria)
- step 4 — layer: local
- step 5 — fix in Services/TaskStateWal.cs, Orchestrators/Drake.cs, Models/Tasks/TaskTracker.cs, Factories/DrakeFactory.cs, Orchestrators/Wyvern.cs; tests in DraCode.KoboldLair.Tests/Services/TaskStateOrderTests.cs; 6/6 targeted green
- step 6 — mutations: checkpoint ignores mark 2/6; unordered 3/6 (one a harness effect); live record 1/6; not logged 1/6; fix-dependent = the two keep-after-mark tests, the order, copy and logging tests; contract pins = the clears-the-log test; Drake's _walGate not covered by a test; full suite 1614/1614
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
