---
id: TASK-307
parent: STORY-061
feature: null
status: in-progress
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-39]
pr: null
github-issue: null
jira-key: null
---

# Warden holds about 33 tools while its prompt says about 20; split it into operations and administration

## Context

`WardenAgent` (`Agents/SubAgents/WardenAgent.cs`) creates 11 tools unconditionally and up to 22 more, most of them
switching on an `action` argument. Its prompt says "You have ~20 tools". Its constructor takes 40 parameters. For
the models this runs on, that many tools makes a wrong pick likelier, and every delegation pays for all the
schemas.

A split the tool list suggests:

- **operations**: task details, progress, retry (task, analysis, verification), cancel task, priority, batch
  operations, pending decisions, execution control, agent status, workspace, notifications, verification report;
- **administration**: agent configuration and limits, user settings (providers), external paths, cost report,
  lifecycle layer, decision gate, preview, delete and reset project.

Dragon's prompt and `delegate_to_council` name the council members, and `TurnReceipt`'s tables classify every
council tool (a test fails until a new tool is added there).

## Acceptance criteria

- [ ] Two council members replace Warden, each with a prompt that names its real tools; no tool is in both
- [ ] Dragon's prompt and the delegation tool route to them; a request spanning both is delegated twice
- [ ] `TurnReceipt` still classifies every tool, and its test passes
- [ ] The existing Warden tests pass against whichever member now owns each tool

## Out of scope

- Splitting the action-switch tools themselves
- Sage, Seeker and Sentinel

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-307` — leave empty until then._

## Progress log

- step 2 — picked; ranked above TASK-311 and TASK-310 on key 4 (self-containment): all three are refactors with no failure mode, and 307's split is already named in its Context, while 311 leaves open whether the basic plan path is deleted and 310 is the largest (5,167 lines)
