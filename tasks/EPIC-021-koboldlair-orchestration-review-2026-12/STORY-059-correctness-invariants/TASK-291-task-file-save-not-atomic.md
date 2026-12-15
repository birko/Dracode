---
id: TASK-291
parent: STORY-059
feature: null
status: done
priority: P0
assignee: agent
picked-by: fix-next
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-18, CR-19]
pr: null
github-issue: null
jira-key: null
---

# A task file cut off mid-write reads as an area with no tasks, and the project goes on without it

## Context

- **CR-18.** `TaskTracker` saves with `File.WriteAllTextAsync` (`Models/Tasks/TaskTracker.cs`, about 393-427),
  which truncates the file in place. A kill mid-write leaves broken JSON. `LoadFromJson` (about line 560) swallows
  the parse error and returns 0 tasks; there is no fallback to the markdown list or the task store.
- **CR-19.** `DrakeExecutionService.CountTasksFromAllFiles` (about line 680) skips an area that loaded 0, so the
  project can reach AwaitingVerification with that area's work missing.

`WriteTaskFileAsync` already refuses to save an empty list over a file that holds tasks (`FileHoldsTasks`), so the
tasks are not overwritten afterwards; but a broken file does not "hold tasks" to that check either. Confirm which
way it reads.

## Acceptance criteria

- [x] Task files are written to a temporary file and swapped in, so a kill leaves the old or the new file whole
- [x] A task file that does not parse is an error the project shows (and the area is not counted as empty), never
      zero tasks
- [x] A project does not leave InProgress while an area's file is unreadable
- [x] Tests: a truncated file on load; a write interrupted before the swap

## Out of scope

- The plan files and `planning-context.json`, unless they share the same write helper

## Human test plan

N/A — fully covered by automated tests.

## Notes

Re-verified at 29706be+: `SaveToJsonFile(Async)` and the markdown save used `File.WriteAllTextAsync` (in place);
`LoadFromJson` caught `JsonException` and returned 0; `CountTasksFromAllFiles` added an area only when it loaded more
than 0, and skipped a missing file with a warning. `FileHoldsTasks` (TASK-178) reads a broken non-empty JSON as holding
tasks, so a Drake that loaded nothing never saved over it; an empty file reads as holding none.

On Windows a swap over a file another process holds open fails (`UnauthorizedAccessException`), as the in-place write
did with a reader holding it (a sharing violation); neither is new, and the save's callers handle a failed save as before.

## Implementation plan

Written inline by `/fix-next` (step 3b; triggers: more than one file, four criteria), no grill.

1. `TaskTracker`'s four saves (JSON and markdown, sync and async) go through Birko's `AtomicFile` (temp file beside the
   target, moved over it) instead of `File.WriteAllText`, which truncates in place.
2. `LoadFromJsonFile(Async)` (so `LoadFromFile(Async)`) throws `TaskFileUnreadableException` for a JSON that is empty or
   does not parse. `LoadFromJson(string)` keeps its lenient contract for callers that pass text.
3. `DrakeExecutionService.CountTasksFromAllFiles` becomes public static and returns `ProjectTaskCount` with the areas it
   could not read (unreadable, or missing); `AllDone` is false while any is listed. The completion check sets the
   project's error message naming them and leaves the status as it is.
4. Where an unreadable file stops the cycle short of the completion check, report it there too: a Drake whose reload
   throws skips its cycle; a project with no Drake created reports from the early return.
5. Tests: `TaskFileAtomicSaveTests`; adjust `VerificationFixTasksTests`' pin of the old zero-tasks read.

## Outcome

A task file is now saved by writing a temp file and swapping it in, so a server killed mid-save leaves the old or the new
file whole. A task file that is empty or not valid JSON is an error instead of "no tasks", and the project cannot reach
AwaitingVerification while any area's file is unreadable or missing: its error message names the areas.

- **Proof (step 6), per part reverted:**
  - in-place writes back: 1/7 fail, `A_reader_never_sees_a_half_written_file_while_saves_run` (3 of 3 runs);
  - the lenient load back: 3/7 fail, `A_cut_off_task_file_is_an_error_never_zero_tasks` (both cases) and
    `A_project_with_an_unreadable_area_is_not_finished`;
  - the old count back: 2/7 fail, `A_project_with_an_unreadable_area_is_not_finished` and
    `A_project_with_a_missing_area_file_is_not_finished`.
  - **Contract pins, not evidence:** `A_write_interrupted_before_the_swap_leaves_the_old_file_whole` and
    `A_project_whose_areas_are_all_read_and_done_is_finished` pass in every revert. The "interrupted write" criterion
    is proved by the concurrent-reader test, which sees every in-place save's truncation window.
- **Judgement calls:**
  - A missing area file blocks completion too, not only an unparseable one: a registered area whose file is gone is
    lost work just the same. Rejected: keeping the old warning-and-skip.
  - No fallback to the markdown list or the task store when the JSON is broken. The markdown lacks the plan links,
    descriptions and retry state, and reading it silently would hide the loss; with atomic saves a broken file now
    means something outside KoboldLair damaged it, which a person should see.
  - The status stays as it is (`InProgress`); only the error message is set. Rejected: a new Failed transition, which
    would stop the other areas' work.
  - `VerificationFixTasksTests.A_Drake_that_cannot_read_a_JSON_holding_tasks_does_not_save_over_it` asserted the old
    zero-tasks read; it now expects the error and keeps its real assertion (the file is not saved over).
- **Flagged, not fixed:** plan files, the plan index, conversation checkpoints and `planning-context.json` are still
  written in place → TASK-314 (spawned at the close).

## Progress log

- step 2 — picked; ranked above TASK-282 because a task file cut off mid-write silently drops an area's tasks and the project finishes without them (key 1: silent data loss) where TASK-282 records wrong results (Done without evidence); TASK-281 (security) is done. Key 6 not reached
- step 3 — verified: held as written (see Notes); also a missing area file was skipped the same way, now covered
- step 3b — planned inline (more than one file, four criteria); no grill, nobody present
- step 4 — layer: local (Birko's AtomicFile already exists; the tracker did not use it)
- step 5 — fix in TaskTracker.cs, TaskFileUnreadableException.cs, DrakeExecutionService.cs; tests in DraCode.KoboldLair.Tests/Services/TaskFileAtomicSaveTests.cs (+ VerificationFixTasksTests adjusted); suite 1508/1508 green
- step 6 — reverted per part: writes 1/7, load 3/7, count 2/7 failed; fix-dependent = A_reader_never_sees_a_half_written_file_while_saves_run, A_cut_off_task_file_is_an_error_never_zero_tasks (x2), A_project_with_an_unreadable_area_is_not_finished, A_project_with_a_missing_area_file_is_not_finished; contract pins = A_write_interrupted_before_the_swap_leaves_the_old_file_whole, A_project_whose_areas_are_all_read_and_done_is_finished
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
