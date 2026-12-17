---
id: TASK-289
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-15, CR-16]
pr: null
github-issue: null
jira-key: null
---

# A Drake's stuck-Kobold sweep fails other projects' Kobolds, and never stops the stuck run

## Context

- **CR-15.** `KoboldFactory.GetStuckKobolds` (`Factories/KoboldFactory.cs:148`) returns every Working Kobold of the
  server past the timeout. `Drake.HandleStuckKoboldsAsync` (`Drake.cs:2705-2745`) calls it with its own project's
  timeout and marks each result Failed, skipping only tasks parked in this Drake. A project with a short timeout
  therefore fails the Kobolds of a project with a long one.
- **CR-16.** The sweep marks the Kobold Failed but does not call `CancelRun`, so a call that truly hangs keeps
  running, and (TASK-290) keeps the execution cycle waiting.

## Acceptance criteria

- [x] A Drake's sweep sees only its own tasks' Kobolds
- [x] A Kobold found stuck has its run cancelled before it is marked Failed
- [x] Regression test: two projects with different timeouts; the longer one's Kobold is untouched by the other's
      sweep

## Out of scope

- The reasoning monitor's own stall rules

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. Add a private `Drake.OwnKobolds` filter: a Kobold is this Drake's when its task is in this Drake's tracker.
2. Route the stuck sweep (`HandleStuckKoboldsAsync`, `GetStuckKobolds`) through it, and the monitor's other two
   reads of the shared factory, which have the same root cause: `GetStatistics` (gates the sweep, feeds the stats
   command) and `UnsummonCompletedKobolds`.
3. Call `CancelRun` for the task before `MarkAsStuck`.
4. Tests in `StuckSweepTests`: two projects with different timeouts, two areas of one project, the cancel, the
   counts and cleanup.

## Outcome

**What was fixed.** Every Drake shares the server's one Kobold factory. A Drake's stuck-Kobold sweep asked that
factory for every Working Kobold past *its own project's* timeout and failed them all, so a project with a one-minute
timeout failed the healthy runs of a project with a one-hour one (and one area's Drake failed another area's Kobolds,
syncing them into nothing since the task was not its own). The sweep also marked a stuck Kobold Failed without
cancelling its run, so a truly hung call went on. Now a Drake sees only the Kobolds of its own tasks
(`Drake.OwnKobolds`), in the sweep, its statistics and its cleanup, and cancels a stuck run before failing it.

**Step 6 split.** With the filter and the cancel removed, 4/4 new tests fail; fix-dependent:
`A_short_timeout_projects_sweep_leaves_a_long_timeout_projects_kobold_working`,
`Another_areas_drake_of_the_same_project_does_not_sweep_its_kobold`, `A_stuck_kobolds_run_is_cancelled_when_it_is_failed`,
`A_drake_counts_and_unsummons_only_its_own_kobolds`. No contract pins. Full suite 1574/1574.

**Judgement calls.**
- Ownership is "the Kobold's task is in this Drake's tracker", not "the Kobold's project is this Drake's project": a
  project has a Drake per area, and only the area's Drake holds the task it would sync. A project-id match would still
  let one area fail another's Kobold.
- `GetStatistics` and `UnsummonCompletedKobolds` were filtered too, though the criteria name only the sweep. They are the
  monitor's other reads of the shared factory, with the same root cause: `WorkingKobolds` gated the sweep on the
  server's count, and the stats command summed each Drake's server-wide count once per Drake.
- The cancel comes before `MarkAsStuck`. A cancelled run leaves the Kobold's status as it is (it saves its plan and
  returns), so the Failed the sweep writes stands and the run's own final sync sees nothing new.
- An unassigned Kobold (no task) is no Drake's and is counted by none; the factory's own statistics still count it.

**Flagged, not fixed.** Whether a hung provider call honours the run's token was not checked; TASK-290 owns the cycle
waiting on runs.

## Progress log

- step 2 — picked; ranked above TASK-299 because one project's sweep fails another project's healthy runs (cross-project interference, a silent wrong result on every cycle where timeouts differ), while TASK-299 loses one project's constraints only when Wyrm replies empty
- step 3 — verified: held (the factory is shared by every Drake, `DrakeFactory` passes one); the same root cause also in `GetStatistics` and `UnsummonCompletedKobolds`, pulled in
- step 3b — planned inline (3 criteria): ownership filter, cancel before fail, tests
- step 4 — layer: local
- step 5 — fix in `Orchestrators/Drake.cs`; tests in `Services/StuckSweepTests.cs`; suite 1574/1574 green
- step 6 — reverted fix: 4/4 failed; fix-dependent = all four StuckSweepTests; contract pins = none
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
