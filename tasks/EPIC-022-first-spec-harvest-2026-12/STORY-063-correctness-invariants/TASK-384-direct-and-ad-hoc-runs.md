---
id: TASK-384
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
findings: [SH-136, SH-138, SH-139, SH-143, SH-137, SH-140, SH-141, SH-142]
pr: null
github-issue: null
jira-key: null
---

# Runs started through the API: lost work, runs that never end

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-136 (P2).** A project run whose planning fails never ends: it stays pending and its watchers hang.
  - Where: `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:427`
  - When: A direct run (POST /api/v1/runs or /kobold, mode project) of a task whose planner call fails or gives no plan: pollers see 'pending' and streams stay open until a restart.
  - Fix: Have the project handler always end the run after ExecuteTaskAsync (publish an error when the Kobold never started, then CompleteRun; both are no-ops after a normal end), or end telemetry in FailPlanning.
- **SH-138 (P2).** Starting a project run resets the area's running tasks to Unassigned, so a task already running can be run twice.
  - Where: `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:404`
  - When: A direct project run (REST or /kobold; the web client does not start runs) lasts past a 30 s pipeline cycle, or is asked for while the pipeline runs a task of the same area.
  - Fix: Run the direct run through the area's one Drake (get or create it under the pipeline's name), or have orphan recovery and the start ask the shared Kobold factory whether any Drake runs the task.
- **SH-139 (P2).** An ad-hoc run reads completed before its work is committed, and loses the work if staging fails.
  - Where: `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:159`
  - When: An ad-hoc client merges the branch as soon as it hears kobold_complete and finds no commit; or git add -A fails (a locked index, an embedded repository without commits) and the finished work is deleted under a run shown as completed.
  - Fix: Commit before the terminal event is published, and keep the worktree and branch once the Kobold has run.
- **SH-143 (P2).** Direct runs ignore Iterations:MaxKoboldIterations and use 30.
  - Where: `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:426`
  - When: A direct project run of a task with a short plan, or any ad-hoc run (which has no plan) needing more than 30 turns: the ad-hoc run fails, the project run ends unfinished and costs an automatic attempt.
  - Fix: Pass Iterations:MaxKoboldIterations on both paths.
- **SH-137 (P3).** With Planning:ExecutionMode "parallel", a project run's id gets no events and the run stays pending.
  - Where: `DraCode.KoboldLair/Orchestrators/Drake.cs:1434`
  - When: A direct project run on a server with parallel plan execution.
  - Needs: KoboldLair:Planning:ExecutionMode = parallel
  - Fix: Publish the batches' events under the run's id and complete it once the parallel run ends; at least complete it in the handler.
- **SH-140 (P3).** Agent type detection ignores every file when the folder's own path contains bin, obj, dist or node_modules.
  - Where: `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:314`
  - When: An ad-hoc run without agentType in a folder such as /srv/bin/app or anything below dist/ or .koboldlair/.
  - Fix: Test the path relative to cwd.
- **SH-141 (P3).** An unreadable subfolder fails an ad-hoc run instead of falling back to the coding agent.
  - Where: `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:277`
  - When: An ad-hoc run without agentType on a repository holding a subfolder the server's user cannot read.
  - Fix: Enumerate with EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true } and materialise inside the try.
- **SH-142 (P3).** Kobolds of ad-hoc runs are never removed from the Kobold factory.
  - Where: `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:149`
  - When: Every ad-hoc run leaves its Kobold with its whole conversation in memory until a restart.
  - Fix: RemoveKobold in a finally of RunAdhocAsync.

## Acceptance criteria

- [x] SH-136 no longer happens
- [x] SH-138 no longer happens
- [x] SH-139 no longer happens
- [x] SH-143 no longer happens
- [x] SH-137 no longer happens
- [x] SH-140 no longer happens
- [x] SH-141 no longer happens
- [x] SH-142 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests (`DirectRunTests`, `ProjectRunModeDrakeReleaseTests`), with a scripted model and real git.

## Implementation plan

- **The end:** `ProjectRunModeHandler` publishes the run's end once its task is finished and committed, whatever happened (SH-136, SH-137); a parallel plan's
  batches report under the run's id and leave the end to it (`Kobold.AssignRunId(id, endsRun: false)`).
- **One Drake, one run:** a project run takes the area's Drake under the pipeline's name (`DrakeFactory.HoldDrake`) and
  `Drake.ExecuteTaskAsync` claims its task; a Drake does not reload while a task is claimed (SH-138).
- **Ad hoc:** commit, then the terminal event; the worktree and branch stay once the Kobold ran, and a worktree with
  uncommitted work is not pruned (SH-139); the Kobold is removed from the factory (SH-142); detection reads paths relative
  to the folder and passes over what it cannot read (SH-140, SH-141).
- **Turns:** both take `Iterations:MaxKoboldIterations` (SH-143).
