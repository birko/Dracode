---
id: TASK-268
parent: STORY-028
feature: FEATURE-031
status: done
priority: P1
assignee: agent
created: 2026-12-11
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# The Kobold, its planner and the checks work from the task's full description

## Context

Found while deciding FEATURE-031 D6 (2026-12-11). Wyvern writes rich task descriptions (context, target files, exports,
"Acceptance criteria: …") into `analysis.json`, but the task record keeps only its title: since commit 5bef1d8 (Feb 2026)
`Wyvern.CreateTaskFilesAsync` builds `[id] Name (depends on: …)`, though its comment still says "Task name: Description".
The Kobold's prompt, its planner, the acceptance check (TASK-025: target files, `Exports:`, prose criteria) and the
checkers (TASK-217, `input.Task.Task`) all work from that title. Only Drake's question answering (TASK-203,
`Drake.AnalysisFacts`) reads the full description.

So in the live runs no prose-criterion card appeared because no check saw the criteria, exports were never checked, and
the intent checker judged "did the task build what was asked" against a title. Once the description arrives, every task
with acceptance criteria would wait on a person (FEATURE-031 D4) unless something settles them first: D6, decided here.

## Acceptance criteria

- [x] A task's full description reaches its Kobold, the planner, the acceptance check and the checkers
- [x] Existing tasks (title only) get their description from `analysis.json`
- [x] FEATURE-031 D6 decided, and prose criteria handled accordingly
- [x] Tests, and a live run in which a task's acceptance criteria are judged

## Human test plan

- [x] A lifecycle-on live run where a task's acceptance criteria reach its Kobold and are judged, without every task waiting on a person (2026-12-11, below)

## Implementation plan

Decided in the grill (2026-12-11): a Description field; all four readers; D6 changed: the intent check settles prose
criteria, TASK-165 cancelled.

1. `TaskRecord.Description` (null: not looked up; empty: none) and `FullText` (title, description, then reopen notes, so a
   check reading up to the first note still reads the description); stored (`TaskEntity`, the task file's JSON). Wyvern
   sets it on each task it creates; `TaskTracker.Rewrite` empties it.
2. `Drake.EnsureDescription`: a task without one reads it from `analysis.json` by its id (`AnalysisFacts`), else none.
   Called when a Kobold is summoned (its `TaskDescription`, which its planner plans from, is `FullText`) and at the
   acceptance check (a recovered task is checked without a run).
3. `TaskAcceptanceService` reads `FullText` (target files and `Exports:` from the description now count); prose criteria
   go to `AcceptanceResult.Criteria`, part of `Passed`. The checkers read `FullText` (`CheckerAgent`, `TaskMaterial`).
4. D6: `ITaskChecker.SettlesCriteria` (the intent checker); `TaskCheckReport.CriteriaJudged` when one ran to its end.
   Settled criteria are listed as judged by the intent check; unsettled ones join `NeedsHuman`, so a person sees them
   (D4) where no settling checker ran.

5. Found in the live runs (todo-cli-3, todo-cli-4), each a false finding the full description caused:
   - every path in the description was a target, so a task was reopened for "todos.json, todo.py, test_todo.py missing",
     files it names as context: targets now come from the title (`TargetText`), the description's first sentence only
     when the title names none, and a bare name of a path already named is that file;
   - an empty `todoapp/__init__.py`, named as context, was an "empty target": an empty `__init__.py` is fine;
   - a prose `Public API:` clause went to a person as "Exports clause not understood" although every checker passed:
     what the export parser cannot settle (prose, a name declared elsewhere, no file to look in) joins the criteria the
     intent check settles.

## Notes

- Tests: `TaskDescriptionTests` (20), four acceptance tests moved to the criteria list. Suite: .NET 1413/1413.
- Mutations: 21 (the full text, the store, Wyvern, the backfill, each reader, the criteria and who settles them), then
  7 for step 5 (the title rule, the first sentence, reopen notes, bare names, the package marker, the exports routing),
  all killed.
- **Live runs** (2026-12-11, scratch daemon, pi-zai, lifecycle on, the todo-cli spec): every task carried its full
  description (1–1.9k characters where it had a title). todo-cli-3 found the target over-reach and was stopped;
  todo-cli-4, on the fixed build: four of five tasks Done, each reopen a fair finding judged against the full description
  (a stray test artifact, sample data shipped beside the CLI, a README showing output the program never prints); one
  task passed with 9 checks, its criteria judged by the intent check; no task waited on a person for its acceptance
  criteria. The one card came from a prose Public API clause under the rule step 5 then changed. The run was stopped
  with the README task on its first reopen; pi-zai's slowness made a full finish a matter of hours.
