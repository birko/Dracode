---
id: TASK-258
parent: STORY-029
feature: FEATURE-032
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-06
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# A WrongAgentType escalation hands the task to a different agent type

## Context

Found 2026-12-06 while grilling TASK-026. On a WrongAgentType escalation, `Drake.HandleEscalationAsync` sets the task
to Unassigned with no agent. Nothing else changes.

- **No new agent type is picked.** The null agent normalises back to "coding" (or the Wyrm's pick for the task text,
  which is what chose the wrong one), so the same kind of agent is likely to run it again.
- **The old plan is reused.** The next run reuses the task's old plan and conversation checkpoint, so it resumes the
  attempt that escalated.
- **The reset is overwritten.** The running Kobold's status sync can overwrite the Unassigned.

FEATURE-032 D4 (brief the new agent on what the previous one tried) depends on this. TASK-026 closed the loop for plan
revision only.

## Acceptance criteria

- [ ] Grill first: who picks the new type (the escalating Kobold's suggestion, Wyrm asked again with the reason,
      excluding the type that failed), and what of the old plan, if anything, the new agent starts from
- [ ] The task's next run is a different agent type than the one that escalated, and it does not resume the old
      conversation checkpoint
- [ ] The new agent is briefed on what the previous one tried and why it escalated (FEATURE-032 D4), through TASK-026's
      resolution-note channel
- [ ] The reset survives the escalating Kobold's status sync
- [ ] Tests for each point

## Out of scope

- Changing how Wyrm picks an agent type for a new task

## Human test plan

- [ ] Make a task escalate WrongAgentType on a throwaway server with a model, and see the task rerun with another agent
      type whose first prompt names the earlier attempt

## Implementation plan

_Populated by `/tasks plan TASK-258` — leave empty until then._
