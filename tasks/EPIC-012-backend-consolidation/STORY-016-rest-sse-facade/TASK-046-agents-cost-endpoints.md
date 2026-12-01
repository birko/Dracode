---
id: TASK-046
parent: STORY-016
feature: FEATURE-018
status: done
priority: P2
assignee: ai
created: 2026-06-11
depends-on: [TASK-042, TASK-139]
blocks: []
pr: null
github-issue: null
jira-key: null
---

# agents/active + cost-report endpoints

## Context

Read-only operational endpoints over existing services: `GET /api/v1/agents/active` (running Drakes/Kobolds, from the agent-status machinery) and `GET /api/v1/cost-report?period=daily|monthly` (over the existing cost-tracking `SqlUsageRepository` / `view_cost_report` logic).

## Acceptance criteria

- [x] `GET /api/v1/agents/active` returns currently running Drakes/Kobolds (wraps existing agent-status service)
- [x] `GET /api/v1/cost-report?period=daily|monthly` returns usage/cost (wraps existing cost-tracking)
- [x] Both behind auth; scoping applied where ownership is relevant
- [x] Tests: shapes match the existing tool outputs

## Out of scope

- New cost-tracking logic (reuse existing)

## Human test plan

- [x] N/A — fully covered by automated tests

## Implementation plan

Decided with the owner 2026-12-01: (1) the agent data comes from one shared service; (2) agents are the caller's
projects, every project for an admin with `?scope=all`; (3) the cost report is the caller's own projects' usage,
and for an admin every record, by project too, with the budgets.

1. Red: `AgentsAndCostEndpointsTests` (7): the caller's running projects only (a GitHub owner, a `service:` owner),
   idle ones left out, `scope=all` widening only an admin's view; own usage by provider today and this month, last
   month's left out, no project breakdown or budgets for a non-admin; an admin's totals, by project with names, and the
   budgets; an unknown period 400; both 401 without a token.
2. `Server/Services/AgentStatusService` (`Running(projects)`, `For(project)`), moved out of `DragonService`, which now
   calls it for Warden's `agent_status`; registered for the endpoint.
3. `SqlUsageRepository.GetUsageByProviderAndProjectAsync(from, to)`: one aggregate grouped by provider and project.
4. `Api/AgentsAndCostEndpoints.cs`, replacing TASK-042's stub: `GET /api/v1/agents/active[?scope=all]` returns
   `RunningAgentInfo` (the tool's data); `GET /api/v1/cost-report?period=daily|monthly` (daily the default) returns
   `{ period, from, to, totals, byProvider }`, and for an admin also `byProject` and `budget` (`GET /budgets`' shape,
   from `BudgetSettingsService`).

## Notes

- **Tests:** 899 / 899 (+9: 7 endpoint, 2 `AgentStatusServiceTests`). Dropping the non-admin filter fails the owner's cost test (another owner's spend shows).
- **Windows:** UTC, `[from, to)`; daily is today, monthly the calendar month. A record with no project counts only in
  an admin's report.
- `CostTrackingService.CheckBudgetAsync` reports a budget only once it warns or is exceeded ("none" otherwise), so the
  admin's budget block is `BudgetSettingsService.GetAsync`, the same as `GET /api/v1/budgets`.
- Drakes are covered by `AgentStatusServiceTests` over a real `DrakeFactory`: a project with only a Drake is listed,
  with the Drake's name (its task file's, `api-tasks`), file and tasks done / working / waiting (3, 1, 1, 1), and
  Kobolds and Drakes are counted per project. The endpoint test starts Kobolds only. A Drake's reload reopens a
  Working task no Kobold holds (orphan recovery), so the Drake is read as created.
- **Human test:** N/A as planned.
