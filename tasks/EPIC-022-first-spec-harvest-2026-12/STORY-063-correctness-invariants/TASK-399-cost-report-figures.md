---
id: TASK-399
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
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

- [ ] SH-162 no longer happens
- [ ] SH-169 no longer happens
- [ ] SH-170 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-399` — leave empty until then._
