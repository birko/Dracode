---
id: TASK-235
parent: STORY-042
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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

Cause, proven 2026-11-29 (`StoredTimesStayUtcTests`, red): a `DateTime` written as UTC to a SQLite store reads back
with `DateTimeKind.Unspecified`; 2026-10-31 00:30 UTC reads back and converts to 2026-10-30 23:30 on this machine. The
service groups by `r.RecordedAt.ToUniversalTime().Date`. If `RecordedAt` comes back
from the store without `DateTimeKind.Utc`, `ToUniversalTime` reads it as local time (UTC+1 on this machine) and moves
00:00 on 31 Oct to 23:00 on 30 Oct, outside the window. Any usage recorded in the first hour of a UTC day would then be
charged to the day before, and so would `thisMonthUsd` at a month's start. The same may hold for other readers of
stored times.

## Acceptance criteria

- [x] A failing test, independent of today's date and of the machine's time zone, pins the cause
- [x] Usage recorded at any time of a UTC day is counted on that day, in the overview and in a project's stats
- [x] The stats suite passes on every day of the month

## Out of scope

- Showing days in the viewer's own time zone

## Human test plan

- [x] On a throwaway server, record usage at 00:30 UTC; the homepage's cost by day shows it on that UTC date

## Implementation plan

Decided by the person (2026-11-29), after Birko's answer: by Birko's rule a plain `DateTime` column is a wall clock,
stored as given and read back `Unspecified`; a moment is declared with `[UtcField]` (Birko.Data.SQL.Attributes), which
is normalised to UTC on write and reads back `DateTimeKind.Utc` on every SQL provider (`timestamptz` on PostgreSQL).
The log model's `CreatedAt` / `UpdatedAt` (`TaskRecord.UpdatedAt` among them) are Birko's to mark: Birko TASK-1027,
started, with an ALTER script for DraCode's 13 tables. DraCode waits for it, with no workaround meanwhile.

1. When TASK-1027 is in: rebuild against it and run its ALTER script where PostgreSQL holds DraCode's tables.
2. Mark `UsageRecordEntity.RecordedAt` `[UtcField]`.
3. Audit every DraCode entity `DateTime` that holds a moment (written from `UtcNow`: notifications, decisions, plans,
   history, layouts, service keys, budgets…) and mark it `[UtcField]`, with a round-trip test per entity, and the
   PostgreSQL ALTERs for those columns.
4. `StoredTimesStayUtcTests` and the stats test pass on any day; run the human test plan.

## Notes

- Rows written before `[UtcField]` use another text format on SQLite, so a filter bound equal to one, to the tick,
  misses it; Birko chose not to handle this. A fresh database has none; an existing one (the real `koboldlair.db`) is
  the person's call.
- Done once Birko TASK-1027 was pushed (origin/main 40a0c028): every DraCode entity time that holds a moment, 19 on
  7 entities (pending decisions 5, plans 2, projects 6, tasks 4, usage 1, users 1), is `[UtcField]`. The log model's
  `CreatedAt` / `UpdatedAt` / `PrevUpdatedAt` are Birko's.
- Tests: `StoredTimesStayUtcTests` (a guard that every entity `DateTime` is declared `[UtcField]`; a round trip of every
  entity's times at 00:30Z through SQLite; the usage case), and `EveryStoreOnEveryDatabaseTests` now asserts a usage
  record reads back as the same UTC instant, live on SQLite, InMemory, PostgreSQL and MongoDB. Full suite 864 passed.
- Human test (throwaway server): usage at 2026-12-01 00:30Z showed under 2026-12-01 and in this month's spend. On this
  UTC+1 machine it would have landed on 30 November, outside the month.
- PostgreSQL: an existing `timestamp` column reads correctly as UTC with this build. On a server whose TimeZone is not
  UTC, change the columns to `timestamptz` (the statements `connector.PlanRepair(typeof(X))` lists) before writing
  with this build. Otherwise a write stores the session's wall clock, and the later type change keeps that wrong hour
  (Birko's measurement). SQLite needs nothing.
- Other DraCode readers of stored times are affected the same way: `ProjectStatsService` (usage by day, this month,
  tasks this week). `SqlPendingDecisionRepository` normalises only what it writes.
