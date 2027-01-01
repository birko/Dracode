---
id: TASK-413
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2027-01-01
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# A budget check fails once its tokens pass 2,147,483,647

## Context

Found while fixing TASK-399 (the rest of SH-170), and reproduced on SQLite: two calls of 1.5 billion tokens with a monthly budget set, then `CostTrackingService.CheckBudgetAsync` throws `OverflowException`.

- **Why:** Birko's `StoreUsageRepository` sums tokens together with the cost in every total, and refuses a sum out of `int` range. `UsageRecordModel.TotalTokens` and the summaries' `TotalTokens` are `int`.
- **When:** any one total passes 2,147,483,647 tokens: a day's, a month's, or a project's over its whole life.
- **What fails:**
  - with a budget set for that window, every model call, since `TrackedLlmProvider` checks the budget first;
  - Settings → Budgets and an admin's cost report;
  - a provider's or project's own line in any usage report.
- **Until then:** clearing the budget concerned lets calls through.
- **Fix, in Birko.Framework:** sum tokens as `long`, and make the summaries' `TotalTokens` `long`. DraCode already adds them up as `long`.

## Acceptance criteria

- [x] Birko.Framework sums tokens as `long` (Birko TASK-1186, commit 2693d780)
- [x] A budget check, the Budgets tab and the cost report work past 2,147,483,647 tokens in one total (tests here)

## Out of scope

- A single call's token counts, which fit an `int`

## Human test plan

N/A — covered by automated tests.

## Implementation plan

1. Birko TASK-1186: `UsageRecordModel.TotalTokens` and the summaries' `TotalTokens` are `long`. An existing SQLite, PostgreSQL or MySQL table needs no migration (tested there).
2. Here: tests of the budget check, `view_cost_report`, `GET /cost-report` and `GET /budgets` with more than 2,147,483,647 tokens in one window, on SQLite.
