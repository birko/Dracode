---
id: TASK-399
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-162, SH-169, SH-170]
pr: null
github-issue: null
jira-key: null
---

# Dragon's cost report: budgets, limits and large totals

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-162 (P2).** view_cost_report 'budget' says no budgets are configured when they are, as long as spend is below the warning threshold.
  - Where: `DraCode.KoboldLair/Agents/Tools/ViewCostReportTool.cs:185`
  - When: An admin with a $10 daily budget and $1 spent asks Dragon for the budget status and is told that no budget limits are configured.
  - Needs: Any budget set (in Settings or appsettings)
  - Fix: Report from the live budget values and each scope's spend, as the Budgets tab does.
- **SH-169 (P3).** view_cost_report 'rate_limits' never says rate limiting is off; it lists limits as if enforced.
  - Where: `DraCode.KoboldLair/Agents/Tools/ViewCostReportTool.cs:208`
  - When: An admin asks for rate limits with limits configured but RateLimiting:Enabled false.
  - Needs: RateLimiting:ProviderLimits filled while Enabled=false
  - Fix: Expose the limiter's enabled flag (or read RateLimitConfiguration) and say rate limiting is off.
- **SH-170 (P3).** The cost report can fail with an overflow when a period's tokens exceed 2,147,483,647.
  - Where: `DraCode.KoboldLair.Server/Api/AgentsAndCostEndpoints.cs:60`
  - When: More than 2.1 billion tokens recorded in the month, then GET /cost-report?period=monthly.
  - Fix: Sum as long here, and make the token totals long in Birko's usage summaries.

## Acceptance criteria

- [x] SH-162 no longer happens
- [x] SH-169 no longer happens
- [x] SH-170, here: totals of several providers or projects are added up as `long` (the rest, in Birko's store, is TASK-413)
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

1. `view_cost_report budget` lists every budget set, from the live configuration, with its own spend and state; the project budget for the largest spender and any project near or over it; the task budget as information. It says so when cost tracking is off.
2. `rate_limits` says when limiting is off, before the configured limits.
3. Token totals over several providers or projects are `long` in the tool, `GET /cost-report` and `get_metrics`.

Found while testing: a single total over 2,147,483,647 is refused by Birko's store itself, in the budget check too. Filed as TASK-413.
