---
id: TASK-257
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

# A task refinement changes the task it was asked for

## Context

Found 2026-12-06 while grilling TASK-026. Wyvern is asked to refine a task on a TaskInfeasible, NeedsSplit or
MissingDependency escalation, and nothing it decides is applied.

- **What Wyvern returns.** `Wyvern.RefineTaskAsync` sets the action from the escalation's type, not from the model. It
  keeps the model's reply, at most 200 characters, as `Summary`. It splits no task, adds no dependency and revises no
  task.
- **What Drake does with it.** `Drake.HandleEscalationAsync` marks the task Failed for any action but NoChange. The
  Kobold's status sync can overwrite that, so the task either fails with nothing to replace it or carries on unchanged.
- **Knock-on.** TASK-255's context says Wyvern "applies its own refinement inside the call". It does not; TASK-255's
  "propose without applying" is moot until this task lands.

## Acceptance criteria

- [ ] Grill first: what each action does to the task files (split into which tasks and dependencies, which dependency
      added, what a revision changes) and what happens to the original task
- [ ] The model's answer is parsed (`action`, plus what it names) rather than the action being fixed by the escalation
      type
- [ ] A split, an added dependency and a revision each change the area's tasks through Drake, which saves them, and
      the original task ends in a state the status sync does not overwrite
- [ ] The task hears what was refined (TASK-026's resolution note, through the same channel)
- [ ] A test per action with a scripted Wyvern, and one where the reply cannot be parsed (nothing changes, and the log
      says why)

## Out of scope

- A person approving the refinement first (TASK-255)

## Human test plan

- [ ] Make a task escalate NeedsSplit on a throwaway server with a model, and see the new tasks on the Board in place of
      the original

## Implementation plan

_Populated by `/tasks plan TASK-257` — leave empty until then._
