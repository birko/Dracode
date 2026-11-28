---
id: TASK-213
parent: STORY-052
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-25
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-211, TASK-212]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# A new project gets the full lifecycle layer; an imported one gets what it is missing

## Context

FEATURE-078 D4. A new project starts with readme, project guide, features, tasks and changelog; an imported
project gets only the parts it lacks.

Decisions: FEATURE-078 D4.

## Acceptance criteria

- [x] A new switched-on project starts with the full layer
- [x] Switching on an imported project adds only the parts it lacks and changes nothing it has

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] Switch on an imported project: its existing files are untouched and the missing ones appear

## Implementation plan

Decided with the owner 2026-11-28, after their questions about where KoboldLair keeps its other files and how the
lifecycle skills keep these up to date:
- **Where:** the repository root, beside the specification and the rendered plan for a new project; an imported
  project's own repository, where only missing parts are added.
- **Kept up to date as the skills do:** generated parts re-rendered (`docs/features/`, the guide's conventions block);
  prose seeded once and then the project's (README, AGENTS.md, CHANGELOG, which TASK-216 will write).
- **Guide name:** AGENTS.md.
- **Commits:** a per-project setting, on for a new project, off for an imported one, in the Settings tab and Warden.

Steps:
1. Red: `ProjectLayerTests` (a new repository gets everything and a second run writes nothing; prose kept while
   features and the conventions block follow; an import gets only what it lacks; no local path for an import), project
   tests (a new project's layer committed; an import's left uncommitted; the commit setting), REST and Warden
   assertions, the layer after a plan rendering, and an e2e spec for the Settings tab's commit switch.
2. `Services/ProjectLayer.cs`; `Project.LifecycleCommits` (column); `GitService.CommitFilesAsync` (only the given files).
3. `ProjectService.RefreshLifecycleLayerAsync` / `SetLifecycleCommitsAsync`; called on creation (Dragon, REST), on switching
   on, after each plan rendering and after Wyrm's records.
4. REST `{ commit }` and `lifecycleCommits`; Warden `commits_on` / `commits_off`; the Settings tab's second switch.
5. CLAUDE.md.

## Notes

- 2026-11-28: done. .NET suite 831 passed (one full run failed `TaskAcceptanceGateTests.A_task_reopened_after_its_Kobold_has_gone_gets_its_saved_plan_revised`
  once; it passed 3 of 3 alone and the next full run passed: a timing flake, in a test with no factory and so no
  rendering hook); web e2e 198 passed. Built against a clean worktree of Birko's HEAD (`-p:BirkoSrc=`), because
  `birko-framework-44` had a half-made change in its working tree (TimeSpanField).
- Human test, a throwaway server: an imported git repository with its own README and `docs/features/` was registered
  as Dragon's import does (layer and commits off). Switching the layer on through `PATCH /lifecycle` left both files
  byte-for-byte as they were and added AGENTS.md and CHANGELOG.md, uncommitted (the last commit still "their base").
  AGENTS.md first named the plan by an absolute path on this machine; fixed (an import is told KoboldLair keeps the plan)
  and checked again. A new project created through REST got README (opening with its specification), AGENTS.md,
  CHANGELOG.md and docs/features/, committed as "docs: the lifecycle layer, by KoboldLair" with only those files.
