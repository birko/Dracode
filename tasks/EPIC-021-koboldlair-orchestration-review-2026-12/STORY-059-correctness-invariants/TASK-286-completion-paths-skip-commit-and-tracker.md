---
id: TASK-286
parent: STORY-059
feature: null
status: done
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-8, CR-9, CR-10]
picked-by: fix-next
pr: null
github-issue: null
jira-key: null
---

# Orphan recovery, a failed commit and WAL replay each finish a task outside the one completion path

## Context

`SyncTaskFromKoboldAsync` is the path a finished task normally takes: WAL, acceptance, verification, handoff note,
commit. Three other places end a task without it.

- **CR-8.** Orphan recovery (`Drake.cs:4434-4470`) marks a task with a Completed plan Done through
  `_taskTracker.UpdateTask`: no WAL entry, no commit, no verification, no handoff note. Its uncommitted work stays
  in the worktree, where a later task's `git add -A` takes it into the wrong commit.
- **CR-9.** A failed commit (`Drake.cs:1939-1961`) sets `task.Status = Failed` directly: no WAL, no `SetError`, no
  `ErrorCategory`. The text then classifies as transient, so a git problem buys up to five full reruns.
- **CR-10, plausible.** WAL replay (`Drake.cs:4511`) turns a Done without `CommitSha` into Failed. After a crash
  between the commit and the save, the rerun finds nothing to commit and fails again; a project without git never
  has a `CommitSha`, so every replayed Done is demoted. Reproduce first.

## Acceptance criteria

- [x] Orphan recovery finishes a task through the same completion path as a live run (verification, note, commit)
- [x] A failed commit goes through `UpdateTaskWithWalAsync` with a permanent error category and is not retried as
      transient
- [x] CR-10 is reproduced or shown not to happen; if real, replay checks whether HEAD already holds the task's
      commit, and a project without git is not demoted
- [x] Regression tests for each confirmed case

## Out of scope

- Extracting the completion path into its own class (TASK-310), though this fix may start it

## Human test plan

N/A — fully covered by automated tests.

## Outcome

- **The fix.** Every way a task finishes now goes through the same steps.
  - **CR-8.** Orphan recovery finishes a task whose plan completed the way a live run's end does
    (`Drake.CompleteOrphanedTaskAsync`):
    - in its feature worktree;
    - the Critical verification steps, then the acceptance check;
    - Done through the WAL;
    - the handoff note and the commit.

    It used to set Done directly and leave the work for a later task's commit. The completion helpers take an optional
    Kobold; the commit author is the task's agent type. With no Kobold, "nothing to commit" is not a failure.
  - **CR-9.** A failed or throwing commit goes through `UpdateTaskWithWalAsync` with an explicit `Permanent` category.
    `TaskTracker.SetError` and `WalEntry.ErrorCategory` carry it, so a replay keeps it. A commit with no changes goes
    through the WAL too, with the classifier's category.
  - **CR-10, reproduced by test.** A landed commit appends a WAL entry carrying its SHA (`WalEntry.CommitSha`).
    - A replayed Done takes that SHA and stays Done.
    - A project with no repository keeps a replayed Done.
    - Only a git project's Done with no commit is still demoted for a rerun.
- **Step-6 split: 6/7 failed** with the old behaviour put back (orphan set Done directly, the failed commit set directly,
  no commit lookup or repository check in the replay, the replayed category dropped).
  - **Fix-dependent:**
    - `An_orphaned_task_whose_plan_completed_is_committed_as_it_is_marked_done`;
    - `An_orphaned_task_whose_critical_step_fails_is_reopened_not_done`;
    - `A_failed_commit_fails_the_task_as_a_permanent_error`;
    - `A_done_whose_commit_landed_before_the_crash_stays_done_with_its_commit`;
    - `A_project_without_git_keeps_a_replayed_done`;
    - `A_replayed_error_keeps_the_category_it_was_written_with`.
  - **Contract pin, not evidence:** `A_done_with_no_commit_in_a_git_project_is_still_demoted_for_a_rerun`.
- **Judgement calls.**
  - The commit is recorded in DraCode's WAL rather than looked up in git. Birko's `GitService` has no log search, and a
    `Task-Id` lookup would have to cover every branch and worktree; the WAL is written at the moment it matters.
  - A replay that cannot tell whether a repository exists keeps the old demotion.
  - The acceptance park and escalation now commit with no Kobold too, so an orphan parked for review has its work
    committed as a live run's is. A commit there with nothing left to commit is not a failure.
  - A commit with no changes stays retryable, since a rerun can produce the diff; TASK-288 owns capping it.
- **Flagged, not fixed.** None.

## Implementation plan

1. **The completion helpers take an optional Kobold.** `PassesPostTaskVerificationAsync` / `PostTaskVerificationFailuresAsync`,
   `WriteHandoffNoteAsync`, `CommitTaskCompletionAsync`, `BuildDetailedCommitMessage` (agent type from the Kobold, else
   the task's assigned agent) and `RegisterOutputFilesWithContextAsync` (the plan passed in) work without a live Kobold.
2. **CR-8, orphan recovery completes like a live run.** A task whose plan is Completed now:
   - gets its feature worktree (`SetupFeatureBranchWorktreeAsync`, which reuses an existing one);
   - goes through the Critical verification steps, then the acceptance check;
   - has Done written through `UpdateTaskWithWalAsync`;
   - gets its handoff note and its commit;
   - releases the worktree.
   A failing step or check reopens the task as on the live path.
3. **CR-9, a failed commit is permanent.** `CommitResult.Failed`, and a commit that throws, go through
   `UpdateTaskWithWalAsync(Failed, …, category: Permanent)`. `TaskTracker.SetError` gains an explicit category, and so
   does `WalEntry` (`ErrorCategory`), so a replay keeps it. A commit with no changes goes through the WAL too, but keeps
   the classifier's category: a rerun can produce the diff.
4. **CR-10, the replay reads the landed commit.** `WalEntry` gains `CommitSha`; a commit that lands appends a Done→Done
   entry carrying it. On replay:
   - a Done whose task has a commit entry takes that SHA and stays Done;
   - a project with no repository (no git service, git not installed, or the folder not a repository) keeps a Done
     with no SHA;
   - otherwise the Done is demoted as before (a crash before the commit).
5. **Tests** (`CompletionPathTests`):
   - orphan with a Completed plan in a git repo: committed with `Task-Id`, WAL'd, verification run, handoff path;
   - orphan whose Critical step fails: reopened, not Done;
   - failed commit: Failed with `ErrorCategory` Permanent, and a WAL entry;
   - replay: a Done with a commit entry stays Done with its SHA;
   - replay: a project without git keeps a Done;
   - replay: a git project with a Done and no commit entry is still demoted (contract pin).
6. CLAUDE.md: the Post-task verification / Fix tasks notes where they name these paths.

## Progress log

- step 2 — picked; ranked above TASK-287 because CR-8 is silent corruption (orphan recovery marks a task Done without its commit, so its work is swept into a later task's commit) and CR-9 reruns a git failure as transient, while TASK-287 stalls an area without losing data; TASK-288 loops at a cost; theme key inert (all under STORY-059)
- step 3 — verified: CR-8 held (`RecoverOrphanedTasksAsync` sets Done with `_taskTracker.UpdateTask`: no WAL, no Critical
  verification, no handoff note, no commit; acceptance only when on). CR-9 held (`CommitTaskCompletionAsync` sets
  `task.Status = Failed` and `ErrorMessage` directly; no WAL, no `SetError`, so `ErrorCategory` is never written and the
  recovery job treats the task by its old category or none). CR-10 held on reading: the tracker is loaded from the file
  before the replay, and the commit's `CommitSha` reaches the file only at the save after it, so a crash between the
  commit and that save, or any Done in a project with no repository, replays as Done→Failed. To be reproduced by a test
  in step 5.
- step 3b — planned (several files, 4 criteria); plan written above, no grill (unattended)
- step 4 — layer: local (Birko's GitService has no log search, so the commit is recorded in DraCode's own WAL rather
  than looked up in git)
- step 5 — fix in Orchestrators/Drake.cs, Models/Tasks/TaskTracker.cs, Services/TaskStateWal.cs, CLAUDE.md; tests in DraCode.KoboldLair.Tests/Services/CompletionPathTests.cs; suite 1542/1542 green
- step 6 — reverted fix: 6/7 failed; fix-dependent = the six named in the Outcome; contract pins = A_done_with_no_commit_in_a_git_project_is_still_demoted_for_a_rerun
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
