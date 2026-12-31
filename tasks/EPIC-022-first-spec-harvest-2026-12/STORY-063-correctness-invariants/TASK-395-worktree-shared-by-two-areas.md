---
id: TASK-395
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
findings: [SH-219, SH-220]
pr: null
github-issue: null
jira-key: null
---

# A feature worktree removed while another area uses it

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-219 (P2).** The worktree use count is per Drake (per area), so one area's finished run can force-remove a worktree another area's Kobold is using.
  - Where: `DraCode.KoboldLair/Orchestrators/WorktreeManager.cs:135-179; Drake.cs:191`
  - When: A feature with tasks in two areas running at once: one commits and ends while the other is planning or has written nothing.
  - Needs: drake.maxParallel of 2 or more (default 1), normally with kobold.maxParallel of 2 or more; with the default the second area waits for the work slot
  - Fix: Keep the use count in one place shared by every Drake (the DrakeFactory), and take it when the worktree is set up.
- **SH-220 (P3).** A worktree is not counted as used between being prepared and AcquireWorktree, so a run ending in that gap can remove it.
  - Where: `DraCode.KoboldLair/Orchestrators/Drake.cs:1416,1420,1448`
  - When: A second run of the feature starts (another ready task, or a /kobold project run) in the moments when the first one ends clean.
  - Needs: kobold.maxParallel of 2 or more, or a /kobold project run beside the Drake
  - Fix: Acquire inside the setup, and release when the summon returns null.

## Acceptance criteria

- [x] SH-219 no longer happens
- [x] SH-220 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

1. **SH-219.** The use count in `WorktreeManager` is one for the process instead of one per Drake.
2. **SH-220.** `AcquireFeatureWorktreeAsync` sets the worktree up and counts it as one step, under a gate per repository that the
   check and removal at a run's end take too. A run that could not start gives its use back and leaves the worktree.
3. **Found on the way.**
   - A parallel plan's run, and a run whose last sync threw, never gave their use back, so the worktree stayed. The release is
     now in one `finally` in `Drake.ExecuteClaimedTaskAsync`.
   - A planner revising a waiting task's plan reads the feature's worktree without counting. It now holds it until it is done.

Tests: `WorktreeManagerTests`.
