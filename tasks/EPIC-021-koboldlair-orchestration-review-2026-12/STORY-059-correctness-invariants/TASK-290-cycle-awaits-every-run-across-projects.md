---
id: TASK-290
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-17]
pr: null
github-issue: null
jira-key: null
---

# One execution cycle waits for every Kobold run of every project, so a slow run delays new work everywhere

## Context

`DrakeExecutionService` (`DraCode.KoboldLair.Server/Services/DrakeExecutionService.cs`, about line 100) awaits
`Task.WhenAll` of the runs it started across all projects, and `PeriodicBackgroundService` (about line 40) never
overlaps cycles. A task that becomes ready in project B therefore waits for the slowest run in project A, however
long. Combined with a hung model call that is never cancelled (TASK-289), one run stalls the whole server.

Whether a model call can hang past its provider timeout was not checked; the delay from a merely long run is
certain.

## Acceptance criteria

- [x] A ready task of one project starts within a cycle while another project's run is still going
- [x] The per-project and per-agent parallel limits still hold
- [x] Shutdown still waits for the runs and saves their plans (TASK-121)
- [x] A test shows the first criterion with a run held open

## Out of scope

- Distributing work across servers
- Areas of one project waiting on each other's runs (TASK-321)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `DrakeExecutionService.ExecuteCycleAsync` starts each project's work (`ProcessProjectAsync` under the project
   throttle) and does not await it. The work is kept per project (`_projectWork`); a project whose work from an earlier
   cycle is still going is skipped this cycle, so nothing within a project overlaps itself (a Drake's reload and orphan
   recovery never run beside its own runs, as before). Finished entries are dropped each cycle.
2. Shutdown: `StopAsync` waits, after the base has cancelled the stopping token and the loop has ended, for every
   project's work (bounded by the host's shutdown token), so runs still save their plans (TASK-121).
3. `WhenIdleAsync` (internal) awaits the work in flight, for tests; `BlockedAreaDrakeTests`' runner uses it.
4. Test (`ExecutionCycleTests`): a held-open run in project A; the next cycle starts project B's ready task while A's
   run is still going, and does not start A's work again; limits are the factory's, unchanged.
5. CLAUDE.md's DrakeExecutionService bullet.

Granularity is per project, not per area: an area's slow run still delays its project's other areas until it ends
(spawned if it stands after the fix).

## Outcome

The execution cycle no longer waits for the runs it starts. `DrakeExecutionService.ExecuteCycleAsync` starts each
project's work (`RunProjectAsync`: the project throttle, then `ProcessProjectAsync`) and keeps it in `_projectWork`;
a project whose work from an earlier cycle is still going is skipped, and finished entries are dropped each cycle. So
a ready task in project B starts on B's next cycle however long project A's run takes. `StopAsync` waits, after the
loop has stopped, for every project's work (bounded by the host's shutdown token): runs were given the stopping token,
so each still saves its plan and ends before `ShutdownFlushService` flushes (TASK-121).

**Proof (step 6).** With the old cycle back (awaiting every project), both new tests failed:
`A_project_whose_run_is_still_going_does_not_hold_up_another_projects_next_cycle` and
`Shutdown_waits_for_the_project_work_still_going` (the latter at its first cycle). With the new cycle kept and only
the shutdown wait removed, `Shutdown_waits_for_the_project_work_still_going` failed alone, so the wait is proven on its
own. No contract pins among the new tests. `BlockedAreaDrakeTests` now awaits the cycle's work (`WhenIdleAsync`) and
passes unchanged otherwise. Full suite 1589/1589.

**Judgement calls.**
- Per project, not per run or per area: a Drake's reload recovers as orphans the Working tasks with no Kobold mapped,
  and has never run beside its own runs; detaching per run would put it there. Per area is TASK-321.
- The parallel limits are untouched: the Kobold factory still refuses a run past a project's `maxParallel`, and the
  project throttle still bounds how many projects are processed at once (criterion 2 rests on the code being
  unchanged; no new test measures it).
- `ProcessProjectAsync` became `protected virtual` as the test seam: the Kobold factory has no seam for a model, and
  the defect lives in the cycle, not in a run.
- A test that hung under the old code instead of failing was bounded (`WaitAsync`), so the proof reads as failures.

**Flagged, not fixed.** TASK-321 (P3): a slow run in one area still delays its project's other areas.

## Progress log

- step 2 — picked; ranked above TASK-294 because one slow or hung run stalls new work for every project on the server (reachable by any long run), while TASK-294's malformed tool call ends one run, and its fix is upstream in Birko.AI
- step 3 — verified: held. `ExecuteCycleAsync` awaits `Task.WhenAll` over every project, each awaiting every Drake's runs, and `PeriodicBackgroundService` skips a cycle while one is running
- step 3b — planned: /tasks plan --no-grill (4 criteria, two files)
- step 4 — layer: local
- step 5 — fix in `Server/Services/DrakeExecutionService.cs`, CLAUDE.md; tests in `Tests/Services/ExecutionCycleTests.cs` (and `BlockedAreaDrakeTests`' runner); suite 1589/1589 green; spawned TASK-321
- step 6 — reverted fix: 2/2 failed; shutdown wait alone removed: 1/2 failed; fix-dependent = both new tests; contract pins = none
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
