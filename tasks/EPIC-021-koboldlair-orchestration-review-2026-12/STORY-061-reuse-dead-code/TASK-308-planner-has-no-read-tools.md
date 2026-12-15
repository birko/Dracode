---
id: TASK-308
parent: STORY-061
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-40]
pr: null
github-issue: null
jira-key: null
---

# The Kobold planner cannot read the files it plans to change

## Context

`KoboldPlannerAgent.CreateTools` returns `create_implementation_plan` only. The planner sees a list of workspace
files, a regex extract of their exports ("Module APIs") and the task, and from that must name the files each step
creates or modifies and the identifiers each step should contain (`expected_content`). For a task that changes
existing code it is guessing; the Kobold then finds the plan does not match the file, and escalates WrongApproach.

Wyvern was given read-only tools and several turns for the same reason (TASK-204). The planner's prompt also says
"Working directory:", which nothing it holds can use.

## Acceptance criteria

- [ ] The planner holds `list_files`, `read_file` and `search_code`, read only, in the task's workspace, and may
      take several turns before its plan
- [ ] Its prompt says to read a file before planning a change to it
- [ ] A plan revision (`RevisePlanAsync`) has the same tools
- [ ] A test fails if the planner holds a tool that writes or runs a command

## Out of scope

- Size caps on what the planner reads (TASK-296)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-308` — leave empty until then._
