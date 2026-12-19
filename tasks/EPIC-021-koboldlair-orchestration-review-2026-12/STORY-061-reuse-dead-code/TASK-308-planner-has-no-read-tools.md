---
id: TASK-308
parent: STORY-061
feature: null
status: done
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-40]
pr: null
github-issue: null
jira-key: null
picked-by: fix-next
---

# The Kobold planner cannot read the files it plans to change

## Context

`KoboldPlannerAgent.CreateTools` returns `create_implementation_plan` only. The planner sees a list of workspace
files, a regex extract of their exports ("Module APIs") and the task, and from that must name the files each step
creates or modifies and the identifiers each step should contain (`expected_content`). For a task that changes
existing code it is guessing; the Kobold then finds the plan does not match the file, and escalates WrongApproach.

Wyvern was given read-only tools and several turns for the same reason (TASK-204). The planner's prompt also says
"Working directory:", which nothing it holds can use.

## Acceptance criteria

- [x] The planner holds `list_files`, `read_file` and `search_code`, read only, in the task's workspace, and may
      take several turns before its plan
- [x] Its prompt says to read a file before planning a change to it
- [x] A plan revision (`RevisePlanAsync`) has the same tools
- [x] A test fails if the planner holds a tool that writes or runs a command

**Re-verified 2026-12-19:** the finding holds, and the context below widens it.
- `CreateTools` returns `create_implementation_plan` only.
- Drake builds **one** planner per Drake, working in the project's workspace, and shares it across its tasks. A
  task on a feature branch runs in its worktree (`.worktrees/<branch>/workspace`). So a planner reading its own
  working directory would read the main copy, not the files the task changes.
- Birko's tools read the agent's `Options.WorkingDirectory` at call time, and plan runs on one planner can be
  concurrent (TASK-195's capture). So the directory cannot be switched on the shared planner; each plan needs its
  own copy.
- The planner gets 5 turns (`CreatePlanAsync`'s default; `RevisePlanAsync` uses `Options.MaxIterations` or 5).

## Out of scope

- Size caps on what the planner reads (TASK-296)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `KoboldPlannerAgent.CreateTools`: `create_implementation_plan` plus Birko's `ListFilesTool`, `ReadFileTool` and
   `SearchCodeTool`, the overseer's read-only set (TASK-204).
2. `KoboldPlannerAgent.InWorkspace(workingDirectory, allowedPaths)`: a planner on the same provider, with a copy of
   its options pointing at the task's workspace and its granted paths. Each plan and each revision runs on its own
   copy, so concurrent plans never share a directory.
3. `PlannerTurns` = 8, as Wyvern's `OverseerTurns`. It is `CreatePlanAsync`'s default and the revision's budget;
   reading takes turns before the plan.
4. Prompt: "Working directory" becomes a short rule. Read an existing file before planning a change to it, look
   around with `list_files` and `search_code`, then call `create_implementation_plan`. Kept short (TASK-306's
   territory).
5. Callers:
   - `Kobold.EnsurePlanAsync` plans with `planner.InWorkspace(Agent.Options.WorkingDirectory,
     Agent.Options.AllowedExternalPaths)`, which is the worktree when the task has one.
   - Drake's two `RevisePlanAsync` calls, the WrongApproach route and the re-proposal, go through
     `PlannerFor(task, kobold)`. That is a live Kobold's workspace and paths; otherwise the feature worktree's
     workspace (`SetupFeatureBranchWorktreeAsync`, which reuses one) or `ResolveWorkspacePath()`, with
     `GrantedPathsFor`.
6. Tests in `KoboldPlannerReadToolsTests`:
   - the planner holds exactly the four tools, and none writes, edits, deletes, moves or runs a command;
   - a scripted planner that reads a file and then plans gets the file's text back, read from the `InWorkspace`
     directory and not the shared planner's;
   - a revision on `InWorkspace` reads there too;
   - the prompt says to read before planning a change.
7. Mutations:
   - write tools added;
   - `InWorkspace` ignoring its directory;
   - EnsurePlanAsync planning on the shared planner;
   - the prompt rule removed.

## Outcome

**The fix.** The Kobold planner can now read the code it plans against.

- **Its tools.** It holds `list_files`, `read_file` and `search_code` beside `create_implementation_plan`. That is the
  overseer's read-only set (TASK-204), with nothing that writes or runs.
- **Its turns.** It gets `PlannerTurns` (8) turns for a plan and for a revision.
- **Its prompt.** It is told to read a file that exists before planning a change to it.
- **Where it reads.** Drake holds one planner for all of its tasks, and a feature task works in its own worktree.
  Birko's tools read the agent's directory at call time, and plans on the shared planner can run at once. So each
  plan runs on `InWorkspace(dir, paths)`, a copy of the planner reading the task's own workspace:
  - `Kobold.EnsurePlanAsync` plans with the Kobold's directory and granted paths;
  - Drake's two revision calls (the WrongApproach route and a re-proposal) use `PlannerForAsync`: a live Kobold's
    workspace, else the feature worktree's, else the project's, with the granted paths.

**Proof (step 6).** Mutations against the 6 tests in `KoboldPlannerReadToolsTests`, all restored and checked with
`cmp`:

| Mutation | Failed | Tests that failed |
|---|---|---|
| a write tool added | 1/6 | `The_planner_reads_and_plans_and_never_writes_or_runs_anything` |
| `InWorkspace` ignoring its directory | 3/6 | `A_plan_reads_the_task_workspace_not_the_shared_planners`, `A_revision_reads_the_task_workspace_too`, `A_Kobold_in_a_worktree_plans_from_its_worktree` |
| `EnsurePlanAsync` planning on the shared planner | 1/6 | `A_Kobold_in_a_worktree_plans_from_its_worktree` |
| `PlannerForAsync` returning the shared planner | 1/6 | `Drakes_revision_planner_reads_the_live_Kobolds_workspace_else_the_projects` |
| the prompt's rule removed | 1/6 | `The_prompt_says_to_read_a_file_before_planning_a_change_to_it` |
| main's tool set (the plan tool only) | 4/6 | — |

Every test is fix-dependent. **Not covered by a test:** that the two Drake call sites use `PlannerForAsync`. That
wiring is checked by reading the code. A route-level test would need a WrongApproach escalation with a live Kobold
in a worktree, and that cost outweighed the two-line call it guards.

**Judgement calls.**
- I made a copy per plan rather than switching the shared planner's directory, which concurrent plans would race
  on.
- Without a live Kobold, `PlannerForAsync` goes through `SetupFeatureBranchWorktreeAsync`, which reuses the feature
  worktree or creates it. The task's next run would create it anyway, so a revision may now create it a little
  earlier.
- Rejected: the Kobold's own tools for the planner. They include writes and commands, and a planner that edits files
  would change the workspace before any step ran.

**Flagged, not fixed.** None. The size caps on what the planner reads are Birko's per-result cap (TASK-1100), and
TASK-296's out-of-scope note names them.

## Progress log

- step 2 — picked; ranked first in STORY-061 because a plan that guesses at existing code costs a WrongApproach escalation per wrong guess, where the other reuse tasks cost tokens or tidiness
- step 3 — verified: rescoped: the planner is shared per Drake and works in the main workspace, while a feature task's files are in its worktree; each plan needs its own copy in the task's workspace
- step 3b — planned: written here (several files, four criteria)
- step 4 — layer: local
- step 5 — fix in KoboldPlannerAgent.cs (tools, PlannerTurns, InWorkspace, prompt), Kobold.cs (EnsurePlanAsync), Drake.cs (PlannerForAsync, WrongApproach), Drake.Proposals.cs; tests in DraCode.KoboldLair.Tests/Agents/KoboldPlannerReadToolsTests.cs; 6/6 green; full suite 1689/1690, the one failure PublicAccessTests' open-access guard (TASK-315's known flake), 37/37 rerun alone
- step 6 — mutations: write tool 1/6; InWorkspace ignoring its directory 3/6; EnsurePlanAsync on the shared planner 1/6; PlannerForAsync shared 1/6; prompt rule 1/6; main's tool set 4/6; fix-dependent = all six; restored, cmp clean
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
