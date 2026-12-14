---
id: TASK-274
parent: EPIC-015
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-14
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

# A finished task leaves a handoff note for the tasks that depend on it

## Context

The person asked (2026-12-14) whether a Kobold that finished a task should go on with a following task in the same
context, rather than Drake summoning a new one. Decided: **one Kobold per task stays**; what carries over is a handoff
note.

Why not reuse: everything about a run is keyed by its task id — the plan and the conversation checkpoint
(`KoboldPlanService.LoadPlanAsync` / `SaveConversationCheckpointAsync`, deleted when the task ends, `Drake.cs`
~1415), the spend count (`SpendReader`, `SpendBaselineUsd`), the acceptance check and its checkers
(`PassesAcceptanceAsync`), shared-planning registration and lifecycle events. A carried conversation would also grow
across tasks and carry one task's mistakes into the next. `Kobold.Reset()` ("for reuse") exists and nothing calls it.

What a dependent task gets today (`Drake.BuildDependencyContextAsync`, `Drake.cs` ~4759-4883): each Done
dependency's description, agent type, commit, step and iteration counts, up to two retry errors cut to 60 characters,
and up to 20 output file paths; plus module API signatures and the person's answers for those tasks. Not what the
Kobold learned: the choices it made, the conventions it set, what is unfinished or fragile, what not to redo. The next
Kobold re-reads the files and guesses.

## Acceptance criteria

- [ ] When a task is Done, a short handoff note is stored with it: what was built (files and public names), choices
      made and why, anything left unfinished or fragile, and what a following task should not redo. Written from what
      the run already has (its plan's step outputs and notes, its final reflection), or by one short model call; the
      choice is recorded here.
- [ ] `BuildDependencyContextAsync` includes the note of each Done dependency (direct ones; capped in size), beside
      what it gives now.
- [ ] The note survives a restart and is shown in the task's details (Warden's `view_task_details`, the REST task
      view).
- [ ] Tests: a dependent task's prompt carries its dependency's note; a task with no note gets what it gets today.

## Out of scope

- Reusing a Kobold or its conversation across tasks (decided against, above).
- Wyvern merging tasks that share one context into one task at analysis: a separate idea, file it if wanted.
- Notes for tasks that are not dependencies (siblings in the same area).

## Human test plan

- [ ] A live run with two tasks where the second depends on the first (for example, a module and a script that
      uses it): the second task's first prompt carries the first task's note, and the second Kobold does not re-read
      or rewrite what the note says is done. Expected: the note is visible in the log or task details.

## Implementation plan

_Populated by `/tasks plan TASK-274` — leave empty until then._
