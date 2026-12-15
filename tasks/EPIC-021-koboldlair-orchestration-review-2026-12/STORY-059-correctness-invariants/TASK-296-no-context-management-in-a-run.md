---
id: TASK-296
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-27]
pr: null
github-issue: null
jira-key: null
---

# A run's conversation is never trimmed and tool output is uncapped, so a large read fails the task

## Context

- Birko's `Agent` never trims during a run. `ConversationTrimmer` runs only when a checkpoint is saved
  (`Services/KoboldPlanService.cs`, about line 732), and counts messages, not size.
- Tool output is returned whole: `ReadFileTool.cs` (about line 32), `RunCommandTool.cs` (81), `SearchCodeTool.cs`
  (90). `list_files` and `search_code` do not skip `node_modules` or `.git`.
- The first prompt holds the whole specification (`Kobold.cs:1672`) and a workspace file list that leaves out
  `node_modules` only at the root (`Kobold.cs:2009-2016`).
- When the context overflows, the provider answers 400, which classifies as a bad request, and the task fails.

Most of the fix is in Birko.Framework; file its task in that tree when this one is picked.

## Acceptance criteria

- [ ] Each tool result is capped, and a cut result says so and how to narrow the request
- [ ] `list_files` and `search_code` skip `.git`, `node_modules`, `bin` and `obj` at any depth unless asked for
- [ ] Before a model call the conversation is trimmed to a size budget, keeping the first message and never
      splitting a tool call from its result
- [ ] The first prompt has a size budget; what is cut is named in the prompt
- [ ] A context-length rejection is classified as such and is not retried unchanged
- [ ] Test: a run that reads a file larger than the cap continues

## Out of scope

- Summarising older turns with a model call

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-296` — leave empty until then._
