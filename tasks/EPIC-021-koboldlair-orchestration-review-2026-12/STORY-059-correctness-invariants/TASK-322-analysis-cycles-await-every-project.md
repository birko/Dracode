---
id: TASK-322
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# Wyrm's, Wyvern's and the verification cycles wait for every project, so one slow analysis or check delays every other project's

## Context

Filed after TASK-290, which stopped the execution cycle from waiting on every project's runs. Three services
still do what it did:

- `WyrmProcessingService.ExecuteCycleAsync` (`DraCode.KoboldLair.Server/Services/WyrmProcessingService.cs`, about line
  52) awaits `Task.WhenAll` of every New project's pre-analysis.
- `WyvernProcessingService` awaits `Task.WhenAll` of every analysis (about line 92) and then of every re-analysis of a
  changed specification (about line 150), one after the other.
- `WyvernVerificationService.ExecuteCycleAsync` (about line 56) awaits every project's verification, whose steps run
  whole builds and test suites (`VerificationCheckRunner`), each up to its timeout.
- `PeriodicBackgroundService` never overlaps cycles, so a project that becomes New, is approved or has its
  specification changed waits for the slowest analysis in another project, however long, and a re-analysis waits for
  every first analysis of the same cycle.

An analysis is a long model call (Wyvern's may take up to `OverseerTurns` turns, and asks for one repair), so a slow or
stuck provider for one project stalls the pipeline before execution for all of them. TASK-290's shape applies: start
each project's analysis and keep it per project, skip a project whose analysis is still going, and have `StopAsync`
wait for the work in flight.

## Acceptance criteria

- [x] A project ready for Wyrm's pre-analysis starts it within a cycle while another project's pre-analysis is still going
- [x] The same for Wyvern's analysis, a re-analysis of a changed specification, and a project's verification
- [x] A project is never analysed twice at once by the same service
- [x] The per-service concurrency limit (`MaxConcurrentProjects`) still holds
- [x] Shutdown waits for the analyses in flight
- [x] Tests with one project's analysis held open, for each service

## Out of scope

- The execution cycle (TASK-290) and areas within a project (TASK-321)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `ProjectWork` (Server/Services): each project's work a cycle started and is still going, by project id.
   `TryStart(projectId, work)` refuses while that project's earlier work runs; a failure is logged and a cancellation
   is an ordinary end, so waiting for the work never throws; `WhenIdleAsync()`.
2. `PeriodicBackgroundService` holds one (`ProjectWork`), and its `StopAsync` waits for it after the cycles stop
   (Drake's TASK-290 override moves here); `WhenIdleAsync()` for tests.
3. `WyrmProcessingService`, `WyvernProcessingService` (analyses and re-analyses, one map), `WyvernVerificationService`
   and `DrakeExecutionService` start each project's work through it and return; each keeps its throttle
   (`MaxConcurrentProjects`) inside the work.
4. Test seams: Wyvern's `AnalyzeProjectAsync` / `ReanalyzeModifiedProjectAsync` and verification's `RunVerificationAsync`
   overridable (Wyrm's `CreateAgent` already is).
5. Tests: per service, one project held open: the cycle returns, another project's work runs to its end, the held
   project is not started twice, shutdown waits for it; `ProjectWork` itself (refusal, failure and cancellation).

## Outcome

**The fix.** Wyrm's, Wyvern's and the verification cycles awaited every project's work, and a cycle never overlaps the
last, so one slow pre-analysis, analysis or verification (a long model call, a whole build and test suite) held every
other project's, and a re-analysis of a changed specification waited for every first analysis of its cycle. Now
TASK-290's shape is one helper, `ProjectWork` (Server/Services): a cycle starts each project's work and returns; a
project whose work is still going is not started again; a failure is logged and a cancellation ends quietly, so waiting
never throws. `PeriodicBackgroundService` holds it, and its `StopAsync` waits for the work in flight (Drake's own
override and map moved there). Each service keeps its throttle (`MaxConcurrentProjects`) inside the work. Test seams:
Wyvern's `AnalyzeProjectAsync` / `ReanalyzeModifiedProjectAsync` and verification's `RunVerificationAsync` are
overridable. `WyrmPreAnalysisTests`' runner now waits for the cycle's work, as Drake's runners already did.

**Step 6, the mutation proof** (`AnalysisCycleTests`, 5 tests), every mutation restored after (files compared):
- Wyrm awaiting every project again: 2/5 failed — both Wyrm tests (`Wyrm_pre_analyses_another_project_while_one_is_held_and_never_starts_the_held_one_twice`,
  `Wyrm_keeps_its_limit_of_five_projects_at_once`).
- Wyvern's re-analyses waiting for the analyses: 1/5 — `Wyvern_analyses_and_reanalyses_other_projects_while_one_analysis_is_held`.
- Verification awaiting every project: 1/5 — `A_projects_verification_runs_while_another_projects_is_held`.
- A project's work started again while running: 3/5 — the Wyvern, verification and `ProjectWork` tests. The Wyrm test's
  "not started twice" missed it: Wyrm's second start reads files before its model call, after the assertion ran.
- `StopAsync` not waiting: 2/5 — the Wyrm and Wyvern tests.
- Wyrm's throttle removed: 1/5 — the limit test.
- A failure not caught by `ProjectWork`: 1/5 — `Project_work_refuses_a_second_start_while_the_first_runs_and_never_throws_when_waited_on`.
- Every test failed under at least one mutation: no pure pin. `ExecutionCycleTests` (TASK-290) stayed green on the
  shared helper.

**Judgement calls.**
- One shared helper on the base class rather than four copies of TASK-290's map: the four services differ only in the
  work they start.
- Wyvern's analyses and re-analyses share one map: a project is in one of the two states at a time, and a re-analysis
  that moves it back to `WyrmAssigned` must not be followed by a second analysis while it runs.
- The throttle stays inside each project's work, so the limit counts work actually running, as before. The limit is tested for Wyrm's
  service; Wyvern's and verification's keep the same throttle code, moved unchanged inside the work.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked; ranked above TASK-301 because one slow or stuck analysis or verification holds every other project's pipeline before execution (the stall TASK-290 removed from execution), where TASK-301's type error is visible to the model and it can retry
- step 3 — verified: held. Wyrm (`ExecuteCycleAsync`), Wyvern (analyses, then re-analyses) and verification each `await Task.WhenAll` of every project's work, and `PeriodicBackgroundService` never overlaps cycles
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (five files, six criteria)
- step 4 — layer: local
- step 5 — fix in Server/Services/ProjectWork.cs (new), PeriodicBackgroundService.cs, DrakeExecutionService.cs, WyrmProcessingService.cs, WyvernProcessingService.cs, WyvernVerificationService.cs; tests in DraCode.KoboldLair.Tests/Services/AnalysisCycleTests.cs; WyrmPreAnalysisTests' runner waits for the work; 5/5 targeted green
- step 6 — mutations: Wyrm awaits 2/5; Wyvern re-analysis waits 1/5; verification awaits 1/5; started again 3/5; stop does not wait 2/5; Wyrm no throttle 1/5; failure not caught 1/5; fix-dependent = all five; contract pins = none; full suite 1639/1639
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
