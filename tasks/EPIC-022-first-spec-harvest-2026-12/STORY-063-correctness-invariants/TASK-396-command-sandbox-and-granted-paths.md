---
id: TASK-396
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-236, SH-232, SH-237, SH-238]
pr: null
github-issue: null
jira-key: null
---

# The sandbox folder is committed; grants on missing folders

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-236 (P2).** The .sandbox folder (home, NuGet, npm and pip caches) can be committed to a new project's repository.
  - Where: `DraCode.KoboldLair/Services/ProjectCommandSandbox.cs:37; Orchestrators/TaskCompletionPipeline.cs:298,311`
  - When: A new project's task without a feature (a verification fix, or a task Wyvern mapped to none) commits after any command restored packages: the caches go into the repository's history.
  - Fix: Write a .gitignore holding '*' into .sandbox, as ForAdHoc does.
- **SH-232 (P3).** A grant to a strict project is reported as giving Kobolds access, which it does not.
  - Where: `DraCode.KoboldLair/Agents/Tools/ExternalPathTool.cs:165-171`
  - When: Granting a path through Keeper to a project in strict mode.
  - Needs: sandboxMode strict
  - Fix: When the mode after the grant is strict, say that the path is stored but closed until the project is relaxed.
- **SH-237 (P3).** A granted folder that is later deleted would stop every command of a relaxed project under bubblewrap.
  - Where: `DraCode.KoboldLair/Services/ProjectCommandSandbox.cs:38,78; Birko.AI/Tools/BubblewrapSandbox.cs:91-92`
  - When: A folder granted to a project is deleted or renamed later, on Linux with bubblewrap working.
  - Needs: Linux with bubblewrap available (the shipped compose file leaves it blocked until a line is uncommented) and a relaxed project
  - Fix: Leave out writable paths that do not exist, or use --bind-try for the granted ones.
- **SH-238 (P3).** Adding a path that does not exist says it 'will be allowed' but never stores it.
  - Where: `DraCode.KoboldLair/Agents/Tools/ExternalPathTool.cs:154-158`
  - When: Asking Keeper to grant a folder that has not been created yet.
  - Fix: Refuse plainly ('create it first'), or add a confirm argument that stores it.

## Acceptance criteria

- [ ] SH-236 no longer happens
- [ ] SH-232 no longer happens
- [ ] SH-237 no longer happens
- [ ] SH-238 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-396` — leave empty until then._
