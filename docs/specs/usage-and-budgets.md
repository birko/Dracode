---
area: usage-and-budgets
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Api/AgentsAndCostEndpoints.cs
  - DraCode.KoboldLair.Server/Api/BudgetEndpoints.cs
  - DraCode.KoboldLair.Server/Api/StatsEndpoints.cs
  - DraCode.KoboldLair.Server/Services/AgentStatusService.cs
  - DraCode.KoboldLair.Server/Services/BudgetSettingsService.cs
  - DraCode.KoboldLair.Server/Services/CommandHandlers/MetricsCommandHandler.cs
  - DraCode.KoboldLair.Server/Services/CommandHandlers/StatsCommandHandler.cs
  - DraCode.KoboldLair.Server/Services/ProjectStatsService.cs
  - DraCode.KoboldLair/Agents/Tools/ViewCostReportTool.cs
  - DraCode.KoboldLair/Data/Entities/BudgetSettingsEntity.cs
  - DraCode.KoboldLair/Data/Repositories/Sql/SqlBudgetRepository.cs
  - DraCode.KoboldLair/Data/ResilienceStores.cs
shaped-by: [FEATURE-018, FEATURE-026, FEATURE-033]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Usage, costs and budgets

## Purpose

This capability answers what the agents are doing, how much model usage it has cost, and how much may be spent. Admins set spending budgets here. Signed-in people read their projects' statistics, cost reports and running agents over REST, Dragon reads costs through a tool, and the web client can read server-wide metrics over the `/wyvern` socket. Every model call depends on the budgets kept here, and failure recovery depends on the stored provider circuit state.

## Requirements

### Requirement: Usage records survive a restart

The system SHALL keep model usage records in the configured database, in `AiUsageRecords`, so that reports and budget totals include usage recorded before a restart.

#### Scenario: Spend after a restart

- **Given** usage costing $2 was recorded today
- **When** the server restarts and an admin reads `GET /api/v1/budgets`
- **Then** `spend.todayUsd` still includes the $2

### Requirement: Old usage history is dropped

The system SHALL remove the earlier usage storage, named `usage_records` or `UsageRecordEntity`, whenever it opens the usage store at startup, without carrying its records over.

#### Scenario: Database from an older version

- **Given** a database that still holds a `usage_records` table with rows
- **When** the server starts
- **Then** the table is gone and its usage appears in no report

#### Scenario: Nothing to remove

- **Given** a database without the old storage
- **When** the server starts
- **Then** it starts normally

### Requirement: Provider circuit state survives a restart

The system SHALL keep each provider's circuit breaker state in the database, in `AiCircuitBreakerStates`, and load it at startup. A circuit opens after 3 failures in a row and stays open for 10 minutes.

#### Scenario: Restart while a circuit is open

- **Given** a provider's circuit opened 2 minutes ago
- **When** the server restarts
- **Then** the circuit is still open and allows no retry until 10 minutes after it opened

### Requirement: Budgets come from configuration until an admin changes them

The system SHALL use the budgets in `KoboldLair:CostTracking:Budget` while no change has been saved. By default the daily, monthly, project and task budgets are 0, meaning none, and the warning threshold is 80 percent.

#### Scenario: Never changed

- **Given** no budget has been saved and configuration sets `DailyBudgetUsd` to 50
- **When** an admin reads `GET /api/v1/budgets`
- **Then** `dailyBudgetUsd` is 50

### Requirement: Saved budgets win over configuration

The system SHALL store an admin's budgets in the database and, at every later start, put the stored values in force over those in configuration.

#### Scenario: Restart after a change

- **Given** configuration has a daily budget of 50 and an admin saved 20
- **When** the server restarts
- **Then** the daily budget in force is 20

#### Scenario: Saved zero

- **Given** configuration has a daily budget of 50 and an admin saved 0
- **When** the server restarts
- **Then** there is no daily budget

### Requirement: A budget change applies at once

The system SHALL put a saved budget change in force without a restart, so the next model call is checked against the new values.

#### Scenario: Budget lowered below today's spend

- **Given** cost tracking is on, today's spend is $10 and there is no daily budget
- **When** an admin saves a daily budget of 5
- **Then** the next model call is refused with a "Budget exceeded (daily)" error

### Requirement: Only configuration managers see and change budgets

The system SHALL allow `GET` and `PUT /api/v1/budgets` only to callers holding the `manage_config` permission.

#### Scenario: Ordinary user

- **Given** a signed-in caller with the `user` role
- **When** they call `GET /api/v1/budgets`
- **Then** the answer is 403 naming `manage_config` as the required permission

### Requirement: Budgets are shown beside current spend

The system SHALL answer `GET /api/v1/budgets` with the budgets and threshold in force, whether they can be edited, the server-wide spend for today and for this calendar month (UTC), and the project that has spent most over all time.

#### Scenario: Spend recorded

- **Given** two projects have recorded spend of $3 and $7
- **When** an admin reads the budgets
- **Then** `spend.topProject` is the $7 project, with its id, name and `spentUsd`

#### Scenario: No spend by any project

- **Given** no usage has been recorded
- **When** an admin reads the budgets
- **Then** `todayUsd` and `thisMonthUsd` are 0 and `topProject` is null

### Requirement: Budget values are validated

The system SHALL refuse a budget change in which any budget is below 0 or the warning threshold is outside 1 to 100 percent, with status 400 and a message, and save nothing.

#### Scenario: Negative budget

- **Given** a caller with `manage_config`
- **When** they send `PUT /api/v1/budgets` with `dailyBudgetUsd` -1
- **Then** the answer is 400 "A budget is 0 (no budget) or more."

#### Scenario: Threshold out of range

- **Given** a caller with `manage_config`
- **When** they send a valid set of budgets with `warningThresholdPercent` 0
- **Then** the answer is 400 "The warning threshold is between 1 and 100 percent."

### Requirement: A budget update replaces the daily, monthly and project budgets

The system SHALL treat `PUT /api/v1/budgets` as a full replacement of the daily, monthly and project budgets: one left out of the request is saved as 0, meaning no budget.

#### Scenario: Monthly budget left out

- **Given** a monthly budget of 500 is in force
- **When** an admin sends `dailyBudgetUsd` 20, `projectBudgetUsd` 100 and `warningThresholdPercent` 80 only
- **Then** the change is saved and the monthly budget is 0

### Requirement: The task budget is optional in an update

The system SHALL keep the task budget in force when a budget update leaves out `taskBudgetUsd` or sends it as null.

#### Scenario: Update from a client that does not send it

- **Given** a task budget of 2 is in force
- **When** an admin saves the other four values without `taskBudgetUsd`
- **Then** the task budget is still 2

### Requirement: Cost report covers today or this month

The system SHALL answer `GET /api/v1/cost-report` with total requests, tokens and cost, and the same by provider, highest cost first, for the current UTC day (`period=daily`, the default) or calendar month (`period=monthly`). Costs are in USD, rounded to 6 decimals.

#### Scenario: Default period

- **Given** a caller with `view_own`
- **When** they call `GET /api/v1/cost-report` without a period
- **Then** `period` is `daily`, `from` is today at 00:00 UTC and `to` is one day later

#### Scenario: Unknown period

- **Given** a caller with `view_own`
- **When** they ask for `period=weekly`
- **Then** the answer is 400 "period must be 'daily' or 'monthly'"

### Requirement: Cost report is limited to the caller's projects

The system SHALL count in a caller's REST cost report only usage recorded for projects they own, leaving out usage tied to no project, unless the caller holds `view_all`.

#### Scenario: Two owners

- **Given** projects of two different owners both have usage today
- **When** one owner, without `view_all`, reads the cost report
- **Then** the totals hold only their own project's usage, and there is no `byProject` or `budget` in the answer

### Requirement: Administrators get the whole cost report

The system SHALL give a caller holding both `view_own` and `view_all` a cost report over every usage record, adding totals by project and the budgets in force. No scope parameter is needed.

#### Scenario: Usage with no project

- **Given** some usage today belongs to no project
- **When** an admin reads the cost report
- **Then** the totals include it, and `byProject` has an entry with a null `projectId` and `projectName`

### Requirement: Running agents are listed per project

The system SHALL answer `GET /api/v1/agents/active` with only those visible projects that have a live Drake or a Kobold that is assigned or working. Each entry has the project's id, name and status, the counts, each Drake's task counts and each active Kobold's type, status, task and working time.

#### Scenario: One busy project

- **Given** the caller owns one project with a working Kobold and one with nothing running
- **When** they call `GET /api/v1/agents/active`
- **Then** only the busy project is returned

#### Scenario: Finished Kobold

- **Given** a project has a live Drake and one Kobold that has finished
- **When** the caller asks for active agents
- **Then** the project is listed with `activeKobolds` 0 and no Kobold in its list

### Requirement: Wider scope is for administrators only

The system SHALL show a caller's own projects on `GET /api/v1/agents/active` and `GET /api/v1/stats`, and every project only when a caller holding `view_all` asks with `scope=all`.

#### Scenario: Ordinary user asks for everything

- **Given** a caller without `view_all`
- **When** they call `GET /api/v1/stats?scope=all`
- **Then** the answer covers only their own projects

#### Scenario: Admin without the parameter

- **Given** an admin with a subject of their own
- **When** they call `GET /api/v1/stats` without `scope`
- **Then** the answer covers only the projects they own

### Requirement: Project statistics are owner-scoped

The system SHALL answer `GET /api/v1/projects/{id}/stats` with 404 for a project that does not exist or that belongs to someone else, unless the caller holds `view_all`.

#### Scenario: Another owner's project

- **Given** a project owned by another person
- **When** a caller without `view_all` asks for its statistics
- **Then** the answer is 404

### Requirement: Task counts by status and agent type

The system SHALL report a project's stored tasks by status, with every status present even at zero, and by agent type with total, done and failed counts. Tasks with no agent type are counted as `unassigned`.

#### Scenario: Project with only finished tasks

- **Given** a project with 3 tasks, all Done
- **When** its statistics are read
- **Then** `byStatus.Done` is 3 and every other status, such as `Verify` and `Cancelled`, is present with 0

### Requirement: Success rate counts finished tasks only

The system SHALL compute the success rate as Done tasks over Done plus Failed tasks, as a percentage with one decimal, and give null when no task is Done or Failed.

#### Scenario: Mixed results

- **Given** 2 tasks are Done, 1 is Failed and 5 are Unassigned
- **When** the statistics are read
- **Then** `successRate` is 66.7

#### Scenario: Nothing finished

- **Given** every task is Unassigned
- **When** the statistics are read
- **Then** `successRate` is null

### Requirement: Average task duration comes from plans

The system SHALL average the durations of Done tasks whose plan has a completion time, each measured from the earliest step start, or the plan's creation when no step has one, to the plan's completion, and report how many tasks were timed.

#### Scenario: One task has no plan

- **Given** two Done tasks, one with a plan that took 60 seconds and one with no plan
- **When** the project's statistics are read
- **Then** `averageDurationSeconds` is 60 and `timedTasks` is 1

#### Scenario: No timed task

- **Given** no Done task has a completed plan
- **When** the project's statistics are read
- **Then** `averageDurationSeconds` is null

### Requirement: Project cost breakdown

The system SHALL report a project's all-time cost, tokens and requests in total, by provider and model with the highest cost first, and by UTC day, oldest first, listing only days with usage.

#### Scenario: Usage on two separate days

- **Given** a project has usage on 1 March and 4 March only
- **When** its statistics are read
- **Then** `cost.byDay` holds exactly those two dates, in that order

### Requirement: Project spend against its budget

The system SHALL report a project's all-time spend and the percentage of the project budget used, to one decimal, together with the warning threshold. With no project budget, both the budget and the percentage are null.

#### Scenario: Budget set

- **Given** the project budget is 100 and the project has spent $25
- **When** its statistics are read
- **Then** `budget.percentUsed` is 25

#### Scenario: No budget

- **Given** the project budget is 0
- **When** its statistics are read
- **Then** `projectBudgetUsd` and `percentUsed` are null and `spentUsd` is still given

### Requirement: Overview of the caller's projects

The system SHALL answer `GET /api/v1/stats` with how many projects are in scope and active, task counts by status overall and per project, the success rate, and how many tasks are Done and Failed with their last update in the past 7 days.

#### Scenario: Active projects

- **Given** three projects in the Running execution state, one InProgress, one Completed and one Failed, and a fourth that is InProgress but Paused
- **When** the overview is read
- **Then** `projects.total` is 4 and `projects.active` is 1, as Verified, Completed, Failed and non-running projects are not active

### Requirement: Overview costs for the month and last 30 days

The system SHALL include in the overview the cost, tokens and requests of the projects in scope for the current UTC month, the monthly budget (null when none), and a figure for each of the last 30 days, today included, with zeros for days without usage.

#### Scenario: No usage at all

- **Given** the caller's projects have no usage records
- **When** the overview is read
- **Then** `cost.byDay` has 30 entries, all zero, the last one for today

### Requirement: Cost report tool for Dragon's council

The system SHALL offer Keeper a `view_cost_report` tool with the actions `summary` (today by provider), `daily` (each of the last 7 UTC days and their total cost), `project`, `budget` and `rate_limits`. Its figures cover the whole server, not only the session user's projects.

#### Scenario: Nothing used today

- **Given** no usage has been recorded today
- **When** the tool runs with `summary`
- **Then** it answers "No usage recorded today."

#### Scenario: Unknown action

- **Given** the tool is available
- **When** it runs with the action `weekly`
- **Then** it answers "Unknown action: weekly." and lists the valid actions

### Requirement: Cost report tool finds a project by id

The system SHALL give a project's all-time requests, tokens and estimated cost through the tool's `project` action, matching the given value against project ids only.

#### Scenario: Project missing

- **Given** the tool is available
- **When** the `project` action runs without a `project` value
- **Then** it answers "Error: 'project' is required for the 'project' action."

#### Scenario: Project name given

- **Given** a project named "shop" has usage recorded under its id
- **When** the `project` action runs with "shop"
- **Then** it answers "No usage recorded for project 'shop'."

### Requirement: Cost report tool shows budget pressure

The system SHALL report through the tool's `budget` action the first exceeded server-wide budget (daily, then monthly), or else the first at its warning threshold, with spent, budget and remaining amounts. Below every threshold it answers "No budget limits configured.", even when budgets are set.

#### Scenario: Warning

- **Given** a daily budget of 10, a threshold of 80 percent and $9 spent today
- **When** the `budget` action runs
- **Then** it shows status "Warning", scope "daily" and $1.0000 remaining

#### Scenario: Well below the budget

- **Given** a daily budget of 10 and $1 spent today
- **When** the `budget` action runs
- **Then** it answers "No budget limits configured."

### Requirement: Cost report tool lists rate limits

The system SHALL list through the tool's `rate_limits` action each provider with configured limits, showing current requests and tokens against each per-minute and per-day limit above 0.

#### Scenario: No limits configured

- **Given** `KoboldLair:RateLimiting:ProviderLimits` is empty
- **When** the `rate_limits` action runs
- **Then** it answers "No rate limit configurations found."

### Requirement: Usage metrics over the command socket

The system SHALL answer the `/wyvern` command `get_metrics` with server-wide usage totals and usage by provider for the last `timeRangeHours` hours (24 by default), usage by project, the last 7 UTC days, daily or monthly budget status and rate limit counters. It applies no owner filter.

#### Scenario: Default range

- **Given** a client connected to `/wyvern`
- **When** it sends `get_metrics` with no data
- **Then** `timeRangeHours` is 24 and `dailyBreakdown` has 7 entries, today first

#### Scenario: More than 20 projects

- **Given** the server has 25 projects
- **When** a client sends `get_metrics`
- **Then** `byProject` is drawn from the first 20 projects only, leaving out those without usage in the range

### Requirement: Task comparison over the command socket

The system SHALL answer the `/wyvern` command `get_comparison` with a project's tasks, each with its status, priority, agent type, provider, retries, error, output file count, commit and, when it has a plan, the plan's step, iteration, token and duration figures.

#### Scenario: No live Drake

- **Given** a project has task files and no live Drake
- **When** a client sends `get_comparison` with its `projectId`
- **Then** the tasks are read from the project's task files

#### Scenario: Some areas have no live Drake

- **Given** a project has two areas and only one has a live Drake
- **When** a client sends `get_comparison`
- **Then** only the tasks of the area with the live Drake are returned

#### Scenario: Unknown project

- **Given** no project has the id `x`
- **When** a client sends `get_comparison` with `projectId` `x`
- **Then** the response data holds `error` "Project 'x' not found"

### Requirement: Server totals over the command socket

The system SHALL answer the `/wyvern` command `get_stats` with server-wide project counts by status, Dragon session and queue figures, the numbers of live Drakes and Wyverns (the latter under `wyrms`) and the number of working Kobolds.

#### Scenario: One Wyvern loaded

- **Given** one Wyvern and no Drake is live
- **When** a client sends `get_stats`
- **Then** `wyrms` is 1, `drakes` is 0 and `koboldsWorking` is 0

### Requirement: Project list and hierarchy over the command socket

The system SHALL answer the `/wyvern` commands `get_projects` and `get_hierarchy` with every project on the server, whoever owns it. The hierarchy also gives server totals, Dragon's state (`active` with at least one session, else `idle`) and a node for each project that has been assigned a Wyvern.

#### Scenario: Project not yet assigned

- **Given** a New project with no Wyvern assigned
- **When** a client sends `get_hierarchy`
- **Then** the project is in `projects` but has no node under `hierarchy.projects`

### Requirement: One project's agent counts over the command socket

The system SHALL answer the `/wyvern` command `get_project_agents` with the project's number of live Drakes, its number of working Kobolds and whether its Wyvern is loaded (1 or 0).

#### Scenario: Unknown project

- **Given** no project has the id `x`
- **When** a client sends `get_project_agents` with `projectId` `x`
- **Then** it gets an error reply "Project not found: x"

#### Scenario: No data

- **Given** a client connected to `/wyvern`
- **When** it sends `get_project_agents` without data
- **Then** it gets an error reply "This command needs data."
