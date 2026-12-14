---
id: TASK-274
parent: EPIC-015
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: in-progress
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

- [x] When a task is Done, a short handoff note is stored with it: what was built (files and public names), choices
      made and why, anything left unfinished or fragile, and what a following task should not redo. Written from what
      the run already has (its plan's step outputs and notes, its final reflection), or by one short model call; the
      choice is recorded here.
- [x] `BuildDependencyContextAsync` includes the note of each Done dependency (direct ones; capped in size), beside
      what it gives now, and the interface part of their own dependencies' notes; dependencies in other areas are
      found (decided 2026-12-14).
- [x] The note survives a restart and is shown in the task's details (Warden's `view_task_details`, the REST task
      view).
- [x] Tests: a dependent task's prompt carries its dependency's note; a task with no note gets what it gets today.

## Out of scope

- Reusing a Kobold or its conversation across tasks (decided against, above).
- Wyvern merging tasks that share one context into one task at analysis: a separate idea, file it if wanted.
- Notes for tasks that are not dependencies (siblings in the same area).

## Human test plan

- [x] A live run with two tasks where the second depends on the first (for example, a module and a script that
      uses it): the second task's first prompt carries the first task's note (the log's "📎 Dependency context" line
      names it), and the second Kobold does not rewrite or redo what the note says is done. Reading a file it imports
      is the Kobold's own read-before-write rule, not a redo. Expected: the note is visible in the log or task details.
  - **Failed 2026-12-14:** both notes were written and the frontend used the backend's `full_name` without touching
    `users_api.py`, but the prompt was not logged, so the note's arrival was only inferred; the step also expected no
    re-read, which the Kobold's read-before-write rule makes it do once. Reworded, and the dependency context now logs
    which notes it carried.
  - **Passed 2026-12-14:** project `handoff-users-2` (Linux container): `[backend-1]` wrote `users_api.py` and its note
    (interface: `get_users()` → three dicts with `id`, `full_name`, `email`). The log then read "📎 Dependency context
    for frontend-1: handoff notes from [backend-1]; 2288 chars". `[frontend-1]` read `users_api.py` once (its import),
    wrote only `users_page.py`, which prints `1: Ada Lovelace ada@example.com` and so on, and left its own note.

## Implementation plan

**Decided with the person (2026-12-14):**
- **Which notes reach a task.** Its direct dependencies' notes in full, and the *interface* part of their own
  dependencies' notes (one level further). The person's example: a frontend task that links only to an api-client task
  still learns the backend's response shapes.
- **How a note is written.** One short tool-less model call on the planner's model.
- **Dependencies in other areas** are looked up too. Today the dependency context reads only the Drake's own area, so a
  frontend task waiting on a backend task in another area hears nothing about it. Scheduling already waits across
  areas; only the context was missing.

1. **Storage.** `TaskRecord.HandoffNote` (string?). It is kept in the tracker's JSON, and in `TaskEntity` and
   `EntityMapper` (both directions and the update). `EnsureColumns` adds the column to an older table. A rerun that
   reaches Done writes it again.
2. **Writer.** A `HandoffNoteAgent` (tool-less, `OrchestratorAgent`) and an `IHandoffNoteWriter` /
   `HandoffNoteWriter` on the planner's model, its calls tracked under the task's id (`handoff-note`). It reads the
   task's full text, its plan's step outputs and `TaskMaterial.ChangeAsync` (the diff and the touched files), and
   answers in four fixed sections:
   - `## Interface`: routes with request and response shapes, exported names and signatures, file formats, CLI usage;
   - `## Choices`: what was decided and why;
   - `## Unfinished or fragile`;
   - `## Do not redo`.
   The note is capped at 4,000 characters. A failure, or a reply without the sections, stores no note and logs why.
3. **When.** In Drake's run end, after acceptance passes and before `CommitTaskCompletionAsync`, while the task's
   changes are still uncommitted, so the diff is the task's. Through `DrakeFactory.HandoffNotes`, set in `Program.cs`
   and switched by `Planning:HandoffNotes` (on by default).
4. **Reading.** `BuildDependencyContextAsync` looks each dependency up in its own area and then in the other areas
   (`LoadTasksFromOtherAreas`). A Done dependency gets what it gets today, plus its note under "Handoff note".
   Then, once each, the Done dependencies of those dependencies that are not direct ones get their title and only the
   `## Interface` section. Each is capped, the whole section is capped (12,000 characters) and nearest come first.
5. **Shown.** In Warden's `view_task_details` and in the REST task view (`handoffNote`).
6. **Tests.**
   - A finished task stores the writer's note.
   - A writer failure stores none and the task stays Done.
   - A dependent's context carries its dependency's note, and a dependency in another area is found.
   - A dependency of a dependency gives only its interface section.
   - A task with no note gets what it gets today.
   - The note round-trips through `EntityMapper` and shows in the REST view.
   - The writer's parsing keeps only the four sections.
7. **Docs.** CLAUDE.md's Kobold section.
8. **Live run** (human test plan): two tasks where the second depends on the first.
