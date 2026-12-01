---
id: TASK-041
parent: STORY-015
feature: FEATURE-017
status: done
priority: P2
assignee: ai
created: 2026-06-11
depends-on: [TASK-039, TASK-122]
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Widen PathHelper for ad-hoc cwds

> Unblocked 2026-06-23 — TASK-039 (its only `depends-on`) is code-complete (in review); ad-hoc mode now sets the Kobold's `WorkingDirectory` to the worktree, so this task hardens that scope in `PathHelper`.

## Context

Ad-hoc `/kobold` runs operate on arbitrary caller cwds, outside KoboldLair's normal per-project workspace sandbox. `PathHelper` validates all file ops against workspace + allowed paths; it must be widened (or explicitly scoped) for ad-hoc runs **without** weakening sandboxing for the project pipeline.

## Acceptance criteria

- [x] Ad-hoc runs may read/write within their `cwd` worktree; project-pipeline sandboxing is unchanged
- [x] The widened path scope is bounded to the ad-hoc run's worktree, not "any path"
- [x] Attempts to escape the ad-hoc worktree (e.g. `../../`) are still rejected
- [x] Tests: project-mode path validation unchanged; ad-hoc allows its worktree, rejects traversal

## Out of scope

- General reform of the sandbox model
- The ad-hoc run flow itself (TASK-039)

## Human test plan

- [x] Run ad-hoc against a folder, confirm the Kobold can write inside its worktree but a crafted traversal path is rejected

## Implementation plan

What was found first: nothing needed widening. TASK-039 builds an ad-hoc Kobold's options through
`ProviderConfigurationService.GetProviderSettingsForKoboldAgentType(agentType, worktree)`: `WorkingDirectory` is the
run's worktree (`cwd/.koboldlair/.worktrees/r-…`) and there are no allowed external paths. Every Birko file tool (read,
write, edit, append, list, search) checks `PathHelper.IsPathSafe(path, workingDirectory, AllowedExternalPaths)`, so the
run is boxed into its worktree: a `../` out of it, even into the caller's own folder, is refused. A project run keeps its
workspace plus the project's grants (Drake sets them; TASK-122 bounds what may be granted). There is no DraCode
`PathHelper` to change; it is Birko's.

1. `AdHocSandboxTests` (7) pin it through the real tools with the options as the ad-hoc handler builds them: the
   sandbox is the worktree with no external path; reads and writes inside it work; `../../../secret.txt` (the caller's
   file), `../../../escaped.txt` and `../../../../outside.txt` are refused for both read and write and nothing is written;
   an absolute path to the caller's file is refused; a project run writes in its workspace and its granted folder and
   not outside them.

## Notes

- **Tests:** 936 / 936 (+7). They pass on the code as it stands, which is the point; to show they guard it, granting the
  worktree's caller folder (the naive "widening") fails 4 of them.
- **Human test (live, 2026-12-01, the LAN model):** an ad-hoc run on a scratch repo was told to write `hello.txt` and
  then `../../../escaped.txt`. The first returned OK and was committed on the run's branch (`28b6bc7`); the second
  returned "Access denied. Path must be in workspace or an allowed external path."; no `escaped.txt` exists anywhere.
- Out of scope, as the task says (sandbox reform): `run_command` runs a shell in the worktree, and a shell command is
  not path-checked (filed as TASK-245, STORY-057, with TASK-246: the project's sandbox mode is never read); and Birko's
  check does not follow symlinks (Birko TASK-1038, fixed in f4f65d12, not yet pushed; TASK-1039 for search and list).
- FEATURE-017's seven tasks are all done; it waits for its review gate.
