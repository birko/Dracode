---
id: TASK-246
parent: STORY-057
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-01
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-053]
pr: null
github-issue: null
jira-key: null
---

# Sandbox mode enforced, or removed

## Context

Found 2026-12-01 at TASK-041's close. A project's `Security.SandboxMode` is stored (`SecurityJson`), set through
`IProjectRepository.SetSandboxModeAsync` and documented in CLAUDE.md as security modes:

- `workspace` — only the project workspace (the default)
- `relaxed` — workspace and allowed external paths
- `strict` — minimal access, explicit allowlist only

Nothing outside the repositories reads it. Every project behaves as `relaxed`: the workspace and its granted paths are
always open to the file tools, whatever the mode says. A person who set `workspace` or `strict` is told something that
is not so.

## Acceptance criteria

- [ ] Decided: enforce the modes (and what `strict` allows), or remove the setting
- [ ] If enforced: Drake gives a Kobold the granted paths only in `relaxed`; `strict` is defined and enforced; tests for
      each mode
- [ ] If removed: the setting, its column use and its documentation go; nothing reads a mode
- [ ] Until either lands, CLAUDE.md says the mode is not enforced

## Out of scope

- The shell boundary (TASK-245), though the decision here should say which mode gets which shell boundary

## Human test plan

- [ ] A project in `workspace` mode with a granted external path: a Kobold cannot read the granted path (if enforced)

## Implementation plan

_Populated by `/tasks plan TASK-246` — leave empty until then._
