---
id: TASK-304
parent: STORY-060
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-36]
pr: null
github-issue: null
jira-key: null
---

# The valid agent types are typed out in four prompts, and the lists already disagree

## Context

The list of agent types a task may be given is written by hand in:

- `WyrmPreAnalysisAgent`'s system prompt ("VALID Agent Types"), with Quality: debug, test, refactor, documentation;
- the same agent's user message (rule 3 of "CRITICAL RULES"), which lists "Other: diagramming, coding, documentation"
  and leaves out `debug`, `test` and `refactor`;
- `WyrmAgent`'s system prompt (the delegator's catalogue);
- `WyvernAgent`'s system prompt ("VALID agentType Values").

`Services/AgentTypeValidator.cs` holds the list the code enforces and already renders it
(`GetValidTypesString`, used at `Wyvern.cs:1420`). A type added to the validator is unknown to the prompts until
someone edits four strings.

## Acceptance criteria

- [ ] Each of the four prompts renders its list from `AgentTypeValidator` (grouped as today where the grouping helps)
- [ ] Wyrm's user message no longer restates the list its system prompt carries
- [ ] A test fails when a prompt names a type the validator does not know, or omits one it does

## Out of scope

- The delegator's per-type descriptions and selection rules, which stay prose

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-304` — leave empty until then._
