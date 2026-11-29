---
id: TASK-235
parent: STORY-042
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-049]
pr: null
github-issue: null
jira-key: null
---

# The stats overview's cost by day drops usage recorded at midnight UTC, and the suite is red on the 29th

## Context

Found 2026-11-29 while running the suite for TASK-234. On `main` too (checked in a separate worktree),
`StatsEndpointsTests.The_overview_counts_the_callers_projects_tasks_this_week_and_spend_this_month_by_day` fails:

    Expected days.Sum(d => d.GetProperty("costUsd").GetDouble()) to approximate 4.75 +/- 1E-09, but 0.75 differed by 4.0.

The test records usage at `monthStart.AddDays(-1)`, 00:00 UTC on the last day of last month. On the 29th that day
(31 Oct) is the first of the overview's 30 days (`ProjectStatsService.OverviewDays`), so the test expects it counted,
and the service leaves it out.

Likely cause, not yet proven: the service groups by `r.RecordedAt.ToUniversalTime().Date`. If `RecordedAt` comes back
from the store without `DateTimeKind.Utc`, `ToUniversalTime` reads it as local time (UTC+1 on this machine) and moves
00:00 on 31 Oct to 23:00 on 30 Oct, outside the window. Any usage recorded in the first hour of a UTC day would then be
charged to the day before, and so would `thisMonthUsd` at a month's start. The same may hold for other readers of
stored times.

## Acceptance criteria

- [ ] A failing test, independent of today's date and of the machine's time zone, pins the cause
- [ ] Usage recorded at any time of a UTC day is counted on that day, in the overview and in a project's stats
- [ ] The stats suite passes on every day of the month

## Out of scope

- Showing days in the viewer's own time zone

## Human test plan

- [ ] On a throwaway server, record usage at 00:30 UTC; the homepage's cost by day shows it on that UTC date

## Implementation plan

_Populated by `/tasks plan TASK-235` — leave empty until then._
