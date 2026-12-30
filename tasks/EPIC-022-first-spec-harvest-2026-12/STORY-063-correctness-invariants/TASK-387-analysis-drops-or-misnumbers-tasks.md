---
id: TASK-387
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
findings: [SH-69, SH-70, SH-73, SH-74, SH-77]
pr: null
github-issue: null
jira-key: null
---

# An analysis drops or misnumbers tasks

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-69 (P2).** A task with a duplicate id is silently dropped when task files are written.
  - Where: `DraCode.KoboldLair/Orchestrators/Wyvern.cs:1158 CreateTasksAsync`
  - When: The model uses one id in two areas of a one-reply breakdown, or gives new work an id an earlier task has, in a re-analysis.
  - Fix: Rename a clashing id (and the dependencies on it) when the task's name differs from the existing one, as WyvernAnalysisParts does, and log every skipped task.
- **SH-70 (P2).** A new task can depend for ever on a task skipped as already Done.
  - Where: `DraCode.KoboldLair/Orchestrators/Wyvern.cs:1158`
  - When: A re-analysis re-emits a Done task under a new id (against the prompt, but the code has a name check for exactly this) and gives another new task a dependency on that id.
  - Fix: When a task is skipped by name, map its id to the existing task's id in the other new tasks' dependencies (drop it if none).
- **SH-73 (P2).** An analysis fails when it returns only questions that do not pass the checks.
  - Where: `DraCode.KoboldLair/Orchestrators/Wyvern.cs:919`
  - When: The analyzer asks a question without a valid recommended answer (or one failing another ask_human check) and gives no tasks, on an analysis that may ask.
  - Fix: Filter the questions with Askable before the early return; when a one-reply analysis had only invalid questions, analyse again with mayAsk false.
- **SH-74 (P3).** The analysis's total task count is the model's own number, not a count.
  - Where: `DraCode.KoboldLair/Orchestrators/Wyvern.cs:794`
  - When: A one-reply analysis whose model miscounts, copies the example's 15 or omits the field.
  - Fix: Set parsed.TotalTasks to the sum of the areas' tasks after parsing and drop the field from the prompt.
- **SH-77 (P3).** Requirements coverage can point at an unrelated task after the uncovered-requirements reply.
  - Where: `DraCode.KoboldLair/Orchestrators/Wyvern.cs:958`
  - When: An analysis in parts whose uncovered-requirements reply has two or more areas, and a later one reuses an existing task id.
  - Needs: a breakdown too large for one reply (analysis in parts)
  - Fix: Rename ids over the whole gap reply first, then merge the areas and apply the renamed coverage once.

## Acceptance criteria

- [x] SH-69 no longer happens
- [x] SH-70 no longer happens
- [x] SH-73 no longer happens
- [x] SH-74 no longer happens
- [x] SH-77 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

- SH-69, SH-70, SH-77: `WyvernAnalysisParts.SettleIds` gives each task of a reply an id of its own before features, coverage,
  the analysis file and the task files read it. A clash is renamed; a task already written takes its written id; dependencies
  and coverage follow. The one reply, each part and the merged analysis go through it.
- SH-73: a reply with only questions that fail the checks is analysed again without questions; an outline that has areas too
  goes on without them.
- SH-74: `TotalTasks` is counted, and the prompt no longer asks for it.
- A re-analysis that repeats an unfinished task's id under a reworded name now adds it as new work: the ids alone cannot
  tell it from new work under a used id, which was being lost.
