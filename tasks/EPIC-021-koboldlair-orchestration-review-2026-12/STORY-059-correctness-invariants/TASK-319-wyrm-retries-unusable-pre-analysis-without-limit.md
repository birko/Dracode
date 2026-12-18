---
id: TASK-319
parent: STORY-059
feature: null
status: todo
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

- [ ] After a bounded number of consecutive unusable replies the project goes to `Failed` with the reason, and
      `retry_analysis` sends it back to New
- [ ] A failed model call (provider outage, rate limit) does not count toward that bound, or counts with a backoff
- [ ] Tests for both

## Out of scope

- What makes a pre-analysis usable (TASK-299)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-319` — leave empty until then._
