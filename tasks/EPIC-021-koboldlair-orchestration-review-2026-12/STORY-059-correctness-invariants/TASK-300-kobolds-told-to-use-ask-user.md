---
id: TASK-300
parent: STORY-059
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-31]
pr: null
github-issue: null
jira-key: null
---

# Kobolds are told to confirm with ask_user, a tool that always answers with an error on the server

## Context

`Drake.cs:793-797` adds to a Kobold's context, for a project with external paths: "use the ask_user tool to confirm
the location with the user before creating files there". A Kobold's agent keeps Birko's default tools, `ask_user`
among them, and on the server nothing sets a `PromptCallback`, so the tool returns "Error: Console input not
available in library mode" (`Birko.AI/Tools/AskUserTool.cs`, about line 77). The confirmation never happens, and
the model is left to decide. The tool meant for this is `ask_human` (TASK-021), which parks the task. `display_text`
is equally useless on a server run.

## Acceptance criteria

- [ ] The instruction names `ask_human`, and is only given on a run that has it
- [ ] A Kobold on the server does not hold `ask_user` or `display_text`
- [ ] A test fails if a Kobold's prompt names a tool the Kobold does not hold

## Out of scope

- The CLI (`DraCode/Program.cs`), where `ask_user` has a prompt callback and works

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-300` — leave empty until then._
