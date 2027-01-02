---
id: TASK-403
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-42, SH-44, SH-161]
pr: null
github-issue: null
jira-key: null
---

# Long names and texts on PostgreSQL, and the plan index

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-42 (P3).** Two tasks of one project saving plans at the same time can lose one plan-index.json entry.
  - Where: `DraCode.KoboldLair/Services/KoboldPlanService.cs SaveWholePlanAsync (LoadPlanIndexAsync, set, SavePlanIndexAsync); also DeletePlanAsync`
  - When: Two tasks of one project save their first plans within the same few milliseconds, and one of them is resumed before it saves again.
  - Fix: Hold the lock across the whole index update (one UpdateIndexAsync).
- **SH-44 (P3).** On PostgreSQL, plans of tasks with a text over 500 characters cannot be stored in the database.
  - Where: `DraCode.KoboldLair/Data/Entities/PlanEntity.cs:26; Data/Repositories/Sql/SqlPlanRepository.cs:60,80`
  - When: On PostgreSQL, any task whose title and description pass 500 characters is planned.
  - Needs: KoboldLair:Data:Provider=PostgreSQL
  - Fix: Drop the length limit on PlanEntity.TaskDescription (existing columns need altering), or store it cut: the whole text is in PlanDataJson.
- **SH-161 (P3).** On PostgreSQL a project whose name is longer than 36 characters cannot be assigned a Wyvern.
  - Where: `DraCode.KoboldLair/Data/Entities/ProjectEntity.cs:66`
  - When: A project with a name over 36 characters reaches Wyvern's analysis on PostgreSQL.
  - Needs: Data:Provider = PostgreSQL
  - Fix: Store the project's id in WyvernId (or widen the column to the name's 255).

## Acceptance criteria

- [x] SH-42 no longer happens
- [x] SH-44 no longer happens
- [x] SH-161 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests, the PostgreSQL ones with `BIRKO_PG_HOST` set.

## Implementation plan

1. SH-42: the plan index is read, changed and written under one lock (`KoboldPlanService.UpdatePlanIndexAsync`), for a save and a deletion.
2. SH-44: the plan row's texts are cut to their columns (`PlanEntity.Fit`), never inside a surrogate pair. Nothing is lost: a load reads the plan's JSON. An existing database needs no change.
3. SH-161: `Tracking.WyvernId` is the project's id. A project linked before keeps its name there, which nothing looks up.
