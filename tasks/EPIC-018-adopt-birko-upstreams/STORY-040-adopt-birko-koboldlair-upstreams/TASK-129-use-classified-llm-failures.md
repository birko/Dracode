---
id: TASK-129
parent: STORY-040
feature: null
status: done
priority: P2
assignee: ai
created: 2026-10-08
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Use classified LLM failures; retire ErrorClassifier's substring matching

## Context

`Services/ErrorClassifier.cs` (168) decides retry vs fail from error text ("500", "timeout", "quota exceeded" all misfire). Used by `UpdatePlanStepTool`, `TaskTracker`, `FailureRecoveryJob`.

Framework side: Birko TASK-531 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] Retry decisions read the response's classification
- [x] `ErrorClassifier` deleted, or kept only for tool-output text (kept for text alone, by decision)
- [x] Retry-after honoured by the recovery job

## Out of scope

- The framework change itself (Birko TASK-531)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

Decided with the user 2026-12-02:

- **A failed model call is judged by its provider's classification** (Birko's `LlmFailure`, TASK-531). A failure that
  is only text (a step the model marks failed with tool output, an exception, a timeout) keeps `ErrorClassifier`,
  trimmed of the HTTP-status, rate-limit and quota patterns, which now come classified and misfired as text.
- **Retry-After:** the next retry is the later of the usual backoff and `now + Retry-After`.

Path: the Kobold's run (`RunWithOutcomeAsync` on all three paths) → `Kobold.Failure` → Drake
(`SyncTaskFromKoboldAsync` → `UpdateTaskWithWalAsync`, and into the WAL entry) → `TaskTracker.SetError(task, message,
failure)`, which stores the category and the earliest retry → `FailureRecoveryJob`, which reads the stored category.

## Notes

- **Done 2026-12-02.**
  - `Kobold.Failure` holds the run's `LlmFailure`. The basic and plan paths moved from `RunAsync` to
    `RunWithOutcomeAsync`, which returns the same conversation.
  - `WalEntry.Failure` lets a crash replay keep the classification.
  - `TaskTracker.SetError(task, message, failure?)`:
    - the category comes from `failure.IsTransient`, else from the text;
    - the first retry is no sooner than 1 minute nor sooner than Retry-After;
    - a later Retry-After only ever pushes the job's backoff out, never brings it forward.
  - `FailureRecoveryJob.IsPermanent(task)` reads the stored `ErrorCategory`. A task stored before this change without a
    category is read from its text.
- **ErrorClassifier** lost the patterns 429, rate limit, too many requests, 5xx codes and their names, quota exceeded,
  400, 401, 403 and bad request. Network and timeout words, auth and config words, syntax, not found and policy stay.
  An unrecognised text is still transient, so it is retried within the cap, as before.
  `UpdatePlanStepTool` still classifies a failed step's output with it.
- **Tests.**
  - `ClassifiedFailureTests` (6):
    - the provider's category wins over the words (Billing 429 is permanent; a 500 reading "syntax error" is
      transient);
    - "line 500 … syntax error" is permanent;
    - quota words are no longer special;
    - Retry-After against the backoff, both ways;
    - recovery reads the stored category, with the text fallback for older tasks;
    - the WAL round trip;
    - a Kobold keeps its failure.
  - `DrakeClassifiedFailureTests` (2): Drake sets the task's category from a failed Kobold, and from the log on a crash
    replay.
  - Mutations, each caught:
    - ignoring the failure;
    - reading "500" as transient again;
    - ignoring Retry-After;
    - recovery reading the text;
    - the basic path dropping the failure;
    - Drake dropping it (both of its tests).
  - Full suite 1007/1007.
- **Human test:** N/A, as planned. A real provider's 429 and Retry-After are Birko TASK-531's tests, against each
  provider.
