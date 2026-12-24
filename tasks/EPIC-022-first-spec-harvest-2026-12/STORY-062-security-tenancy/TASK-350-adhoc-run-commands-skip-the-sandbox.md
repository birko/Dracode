---
id: TASK-350
parent: STORY-062
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-230]
pr: 281
github-issue: null
jira-key: null
---

# Ad-hoc run commands get the server's environment, secrets included

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-230.** `DraCode.KoboldLair.Server/Services/KoboldRunModeHandlers.cs:144`. CommandSandbox is set only in
  Drake.SummonKoboldAsync (Drake.cs:470). RunAdhocAsync creates its Kobold through KoboldFactory.CreateKobold and
  never sets it, so RunCommandTool.Sandbox is null and the request runs as built, inheriting the process environment
  (JWT secret, master key, provider keys).

## Acceptance criteria

- [x] An ad-hoc run's commands start with the clean environment, and under bubblewrap where it runs
- [x] `RequireCommandSandbox` refuses them where it does not
- [x] The sandbox's home and caches are not committed to the caller's repository
- [x] Tests: a server variable is not visible to an ad-hoc command

## Out of scope

- Other findings of the same harvest

## Human test plan

- [ ] On Linux with bubblewrap: an ad-hoc run's command runs, and cannot read the caller's folder outside the worktree

## Implementation plan

_Populated by `/tasks plan TASK-350` — leave empty until then._
