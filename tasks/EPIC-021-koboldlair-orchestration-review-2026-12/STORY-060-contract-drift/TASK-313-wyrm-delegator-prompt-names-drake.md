---
id: TASK-313
parent: STORY-060
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-1]
pr: null
github-issue: null
jira-key: null
---

# The Wyrm delegator's prompt says Drake invokes it; only `/wyvern`'s task command does

## Context

Found by the close review of TASK-281. `WyrmAgent`'s prompt opens "You are invoked by **Drake** (the supervisor) when a
task is ready to be assigned" and draws `Drake → You → Kobold`. Nothing in Drake calls `WyrmRunner`: the only caller is
`WyrmService.RunWyrmAsync` (`/wyvern`'s task command), which runs the delegator outside any project and stops at the
recommendation; no Kobold is summoned from it. Drake's own agent-type choice goes through Wyvern
(`Wyvern.ChooseAgentTypeAsync`, TASK-258). The prompt tells the model a pipeline position it does not have.

## Acceptance criteria

- [ ] `WyrmAgent`'s prompt describes its real caller and what happens to its choice
- [ ] Whether `/wyvern`'s task command (and so `WyrmRunner`) is still wanted is stated; if not, the follow-up is filed

## Out of scope

- The agent-type list typed into the prompt (TASK-304)
- The delegator's tools (TASK-281)

## Human test plan

N/A — a prompt text change; the agent's tool set and selection are covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-313` — leave empty until then._
