---
id: TASK-319
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# A project whose Wyrm pre-analysis is never usable is retried every minute without limit

## Context

Spawned from TASK-299. An unusable pre-analysis (an empty reply, JSON still broken after one repair, no summary, a
failed model call) now leaves the project New with the reason in `Tracking.ErrorMessage`, and `WyrmProcessingService`
retries it on every cycle (60 s). That is right for a provider outage, which ends. A model that keeps answering
unusably for one specification (too long for its context, a local model that cannot produce the JSON) costs one or two
calls a minute for as long as the server runs, and the person sees only the error message.

Wyvern's failed analysis goes to `Failed`, which `retry_analysis` (`ProjectService.RetryAnalysis`) resets to New.
A bound could count consecutive failures and fail the project after a few, telling a transient failure (a failed
model call, which `LlmFailure` classifies) from a reply that was received and unusable.

## Acceptance criteria

- [x] After a bounded number of consecutive unusable replies the project goes to `Failed` with the reason, and
      `retry_analysis` sends it back to New
- [x] A failed model call (provider outage, rate limit) does not count toward that bound, or counts with a backoff
- [x] Tests for both

## Out of scope

- What makes a pre-analysis usable (TASK-299)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `WyrmPreAnalysisAgent`: its model calls run with `RunWithOutcomeAsync`; a failed or unconfigured call throws
   `ModelCallFailedException` (with the provider's `LlmFailure`). It used to come back as "Error: …" text and fail as an
   unusable reply.
2. `WyrmProcessingService` counts each project's consecutive pre-analyses that failed for another reason (an unusable
   reply). At `MaxUnusablePreAnalyses` (3) the project goes to `Failed` with the reason and a pointer to
   `retry_analysis`, which resets a Failed project to New. A usable pre-analysis clears the count; a failed model call
   neither counts nor clears it (the provider outage that ends). In memory: a restart starts the count afresh.
3. Tests: three unusable replies fail the project, and `RetryAnalysis` sends it back to New with the count cleared; failed
   model calls never fail it; a usable reply between unusable ones starts the count again.

## Outcome

**The fix.** An unusable Wyrm pre-analysis (TASK-299) left the project New, and `WyrmProcessingService` retried it every
cycle without end: for a model that cannot answer a specification, a model call or two a minute for as long as the
server ran. Now:
- Wyrm's model calls run with `RunWithOutcomeAsync`; a failed or unconfigured call throws `ModelCallFailedException`
  with the provider's `LlmFailure`. It used to come back as "Error: …" text and fail as an unusable reply, so an outage
  could not be told from a model that cannot answer.
- The service counts each project's pre-analyses that failed in a row for another reason. At
  `MaxUnusablePreAnalyses` (3) the project goes to `Failed`, its error message saying how many times, why, and to change
  the specification or provider and use `retry_analysis` (which already resets a Failed project to New). A usable
  pre-analysis clears the count; a failed model call neither counts nor clears it.

**Step 6, the mutation proof** (`WyrmRetryBoundTests`, 4 tests), every mutation restored after:
- A failed model call not told apart: 2/4 failed — `Failed_model_calls_never_fail_the_project`,
  `A_failed_model_call_between_unusable_replies_neither_counts_nor_clears_the_count`.
- No bound: 2/4 — `Three_unusable_pre_analyses_in_a_row_fail_the_project_and_retry_analysis_starts_it_afresh` and the
  between-replies test.
- A failed model call clearing the count: 1/4 — the between-replies test.
- A usable pre-analysis keeping the count: 1/4 — `A_usable_pre_analysis_clears_the_count`.
- The count kept after the project failed: 1/4 — the three-in-a-row test (its retried project failed on the first
  reply).
- Every test failed under at least one mutation: no pure pin. `WyrmPreAnalysisTests` (TASK-299) green.

**Judgement calls.**
- The count lives in the service's memory, not on the project: `ProjectTracking`'s fields are database columns, and a
  restart starting the count afresh still bounds the calls, which is the defect.
- A failed model call is not counted at all, rather than counted with a backoff: the provider's own retry policy
  already paces each call, and an outage ends.
- Everything else that fails a pre-analysis counts, not only a reply that would not parse: an unexpected error that
  repeats should stop too.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked; ranked above TASK-321 because a project whose model keeps answering unusably costs one or two model calls a minute without end on the default path, where TASK-321 delays a project's other areas
- step 3 — verified: held. `WyrmProcessingService` leaves an unusable pre-analysis New and retries it every cycle without a bound; a failed model call comes back through `RunAsync` as "Error: …" text and fails `ExtractJson` the same way, so the two cannot be told apart yet
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (several files, three criteria)
- step 4 — layer: local
- step 5 — fix in Agents/ModelCallFailedException.cs (new), Agents/WyrmPreAnalysisAgent.cs, Server/Services/WyrmProcessingService.cs; tests in DraCode.KoboldLair.Tests/Services/WyrmRetryBoundTests.cs; 4/4 targeted green, WyrmPreAnalysisTests green
- step 6 — mutations: model failure not told apart 2/4; no bound 2/4; model failure clears 1/4; success keeps count 1/4; count kept after fail 1/4; fix-dependent = all four; contract pins = none; full suite 1659/1659
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
