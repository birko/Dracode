---
id: TASK-314
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-18]
pr: null
github-issue: null
jira-key: null
---

# Plan files, the plan index, checkpoints and planning-context.json are written in place

## Context

Spawned from TASK-291's out-of-scope line ("the plan files and `planning-context.json`, unless they share the same write
helper": they do not). TASK-291 made task files atomic (Birko's `AtomicFile`). These files are still written with
`File.WriteAllTextAsync`, which truncates in place, so a kill mid-write can leave them cut off:

- `KoboldPlanService.cs` about lines 251 (`plan-index.json`), 389 (`{plan}-plan.json`), 394 (`{plan}-plan.md`) and 749
  (the conversation checkpoint `{plan}-context.json`, TASK-133);
- `SharedPlanningContextService.cs` about line 846 (`planning-context.json`).

Plans also live in the database (`SqlPlanRepository`, TASK-267), so check which copy a load prefers before judging the
damage: a cut-off checkpoint loses a resumed run's conversation; a cut-off index may lose plan lookups. Also check what
each load does with a file that does not parse (TASK-291 made the task file's an error, never empty).

## Acceptance criteria

- [x] Each file above is written through a temp file swapped in
- [x] What each load does with a cut-off file is stated, and none reads it as "nothing there" where that loses work
- [x] A test per writer: an interrupted write leaves the previous file whole

## Out of scope

- Task files (TASK-291, done)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `Services/AtomicText.cs`: `WriteAsync(path, text)` over Birko's `AtomicFile` (UTF-8), the helper TASK-291 kept
   private in `TaskTracker`; `TaskTracker` uses it too.
2. The five writers go through it: `plan-index.json`, `{plan}-plan.json`, `{plan}-plan.md`, `{plan}-context.json`,
   `planning-context.json`.
3. Loads: an unreadable `plan-index.json` is rebuilt from the `*-plan.json` files beside it (each carries its task
   id), never read as empty, since the next save writes the index back; an unreadable `planning-context.json` is
   moved aside to `planning-context.json.unreadable` before the next save writes over it. An unreadable plan file
   or checkpoint stays "none": the plan's stored copy is in the database first, and a checkpoint is only a
   conversation, which a resumed run then starts without.
4. Tests (`DraCode.KoboldLair.Tests/Services/PlanFilesAtomicSaveTests.cs`): for each writer, a reader looping beside
   repeated saves never sees anything but the whole file; a cut-off index loses no other task's entry on the next
   save; a cut-off planning context is kept aside.

## Outcome

**The fix.** The five files were written with `File.WriteAllTextAsync`, which truncates a file before rewriting it, so
a kill mid-write left it cut off. They now go through `AtomicText` (Birko's `AtomicFile`: a temp file swapped in), the
helper TASK-291 kept private in `TaskTracker`, which now uses it too.

**What each load does with a cut-off file** (criterion 2):
- `plan-index.json`: it was read as empty, and the next plan save wrote back an index holding only that plan, losing
  every other task's entry and with it the lookup of its conversation checkpoint. It is now rebuilt from the
  `*-plan.json` files beside it (each carries its task id); a plan file that does not read is left out and logged.
- `{plan}-plan.json`: the plan's stored copy is read from the database first (`SqlPlanRepository`); the file is the
  fallback, and an unreadable one reads as no plan, so the task plans again. Unchanged.
- `{plan}-plan.md`: written for people, never read back.
- `{plan}-context.json` (checkpoint): an unreadable one reads as none, and a resumed run starts its step from the plan
  without the conversation. Unchanged: the conversation cannot be recovered from anything else.
- `planning-context.json`: it was read as none, and the next save wrote a fresh context over it. It is now renamed to
  `planning-context.json.unreadable` (kept for a person) before the context starts afresh.

**Step 6, the mutation proof** (`PlanFilesAtomicSaveTests`, 7 tests), every mutation restored after:
- The helper writing in place: 5/7 failed — the five `…_is_never_seen_cut_off` tests.
- Each writer reverted alone to `File.WriteAllTextAsync`: 1/7 each — the index, plan file, plan markdown, checkpoint
  and planning-context tests, each failing only for its own writer.
- An unreadable index read as empty: 1/7 — `A_cut_off_index_loses_no_other_task_on_the_next_save`.
- The planning context not set aside: 1/7 — `A_cut_off_planning_context_is_kept_aside_not_saved_over`.
- Every test failed under at least one mutation: no pure pin. The "never seen cut off" tests are races (a reader beside
  12 saves of a large file, as TASK-291's); each failed reliably under its mutation here.

**Judgement calls.**
- An unreadable plan file and an unreadable checkpoint stay "none": the database holds the plan, and nothing else holds
  the conversation, so there is nothing to recover them from.
- The planning context is set aside rather than refused: it is statistics and module signatures, rebuilt as Kobolds
  work, and refusing would stop planning for the whole project.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked; ranked above TASK-316 because a kill mid-write can leave a plan, its index or a conversation checkpoint cut off (silent data loss) where TASK-316 stalls an area's scheduling (wrong result); TASK-293's data-loss half is a narrower window by its own account; TASK-294 and TASK-296 lie mostly in Birko.AI
- step 3 — verified: held, and worse for the index: a cut-off `plan-index.json` loads as empty and the next plan save writes back an index holding only that plan, so every other task's checkpoint lookup (which goes through the index) is lost for good. A cut-off plan file falls back to the database copy; a cut-off checkpoint or planning context loads as none
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (several files, three criteria)
- step 4 — layer: local (Birko's AtomicFile is already the tool; these writers just do not use it)
- step 5 — fix in Services/AtomicText.cs (new), Services/KoboldPlanService.cs, Services/SharedPlanningContextService.cs, Models/Tasks/TaskTracker.cs; tests in DraCode.KoboldLair.Tests/Services/PlanFilesAtomicSaveTests.cs; 7/7 targeted green
- step 6 — mutations: helper in place 5/7; each writer reverted alone 1/7 (its own test); index read as empty 1/7; context not set aside 1/7; fix-dependent = all seven; contract pins = none; full suite 1608/1608
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
