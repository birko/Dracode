---
id: TASK-301
parent: STORY-059
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-32]
pr: null
github-issue: null
jira-key: null
---

# update_plan_step and reflect answer a number sent as text with a raw .NET type error

## Context

`UpdatePlanStepTool.cs` (about line 122) and `ReflectionTool.cs` (about line 365) read their integer arguments with
`JsonElement.GetInt32()`. A model that sends `"3"` or `80.0`, which smaller models do, gets an exception message
about JSON value kinds instead of a result. The step is then not marked, and the model usually does not understand
what to change.

## Acceptance criteria

- [ ] Both tools accept an integer, a whole-number float and a numeric string for their integer arguments
- [ ] Anything else is refused with a message naming the argument and what was expected
- [ ] Tests for `3`, `"3"`, `3.0` and `"three"`

## Out of scope

- The same tolerance in Birko's own tools

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-301` — leave empty until then._
