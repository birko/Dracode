---
id: TASK-074
parent: STORY-016
feature: FEATURE-018
status: done
priority: P2
assignee: ai
created: 2026-06-28
depends-on: [TASK-043, TASK-139]
blocks: []
pr: null
github-issue: null
jira-key: null
---

# REST DELETE /projects — match the Dragon delete policy + clean up files

## Context

`DELETE /api/v1/projects/{id}` (TASK-043) calls `IProjectRepository.DeleteAsync(id)` on a project in
**any** execution state and leaves the on-disk project folder behind. The Dragon `delete_project` tool
(`DeleteProjectTool`) is stricter: it only permits deleting **Cancelled** projects and offers a
`deleteFiles` cleanup. The two surfaces diverged on the most destructive operation — surfaced by the
TASK-043 code review. A REST caller can currently delete a Running project out from under live
Drakes/Kobolds and orphan its folder (`specification.md`, features sidecar, `tasks/`, `workspace/`,
`.worktrees/`).

## Acceptance criteria

- [x] `DELETE /projects/{id}` refuses a non-`Cancelled` (Running/Paused/Suspended) project → 409 with a
      message pointing at cancel-first, matching `DeleteProjectTool`'s guard
- [x] On a permitted delete, the on-disk project folder is removed (mirroring the tool's `deleteFiles`),
      not just the registry row
- [x] Extract the shared guard + cleanup so `DeleteProjectTool` and the REST handler call one code path
      (same "can't drift" rationale as `SpecificationService`)
- [x] Tests: delete Running → 409; cancel then delete → 204 + folder gone; ownership still enforced (404)

## Out of scope

- Cascade semantics for worktrees mid-run (covered by existing worktree cleanup)

## Human test plan

- [x] `curl -XDELETE` a Running project → 409; cancel it, delete → 204 and confirm the folder is gone on disk

## Implementation plan

Decided with the owner 2026-12-01: REST gets `PATCH /projects/{id}/execution { state }` (all four states, as Warden's
four tools), since without a way to cancel, REST could never delete; and a REST delete always removes the folder.

1. Red: `ProjectDeletionTests` (refused and kept, folder too, in Running / Paused / Suspended; unknown reads not found;
   Cancelled is final for each other state; the existing tests cancel first) and `ResourceEndpointsTests` (delete a
   running project 409 and it stays; cancel then delete 204 with the folder gone; another caller's project 404 for both;
   pause, resume, suspend, cancel, then resume and pause 409, an unknown state 400; the two older delete tests cancel
   first).
2. `ProjectService.DeleteProjectAsync` holds the guard: `ProjectDeletionResult(Outcome, Message)` with
   `ProjectDeletionOutcome { Deleted, NotFound, NotCancelled }` (`Deleted` kept as a property). `DeleteProjectTool`
   dropped its own check and words the refusal from the result.
3. `SetExecutionState` makes Cancelled final: any change out of it is refused (before, only Cancelled → Running was;
   Paused and Suspended went through, against the documented "permanent").
4. `DELETE /api/v1/projects/{id}` deletes through the service with files (409 when not cancelled);
   `PATCH /api/v1/projects/{id}/execution` (manage_projects, owner-scoped; 400 for an unknown state, 409 for a refused
   change, else the project view).

## Notes

- **Tests:** 910 / 910 (+11). Removing the delete guard fails 4; letting a project leave Cancelled fails 4.
- **Human test (live, 2026-12-01):** on a throwaway server, a new project's `DELETE` was 409 with the cancel-first
  message and its folder stayed; `PATCH` to Cancelled 200; to Running 409; `DELETE` 204, the folder gone from disk,
  `GET` 404.
- The web client has no project delete, so nothing there changes.
- An imported project's own source is still never deleted (the service's rule, `ProjectDeletionTests`).
