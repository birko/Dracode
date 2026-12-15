---
id: TASK-294
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-25]
pr: null
github-issue: null
jira-key: null
---

# One tool call with malformed JSON arguments fails the whole run

## Context

`Birko.AI/Providers/LlmProviderBase.cs` (about line 496) deserialises each tool call's arguments inside the
try that covers the whole response. Bad JSON from the model becomes `LlmResponse.Error`, the Kobold's run fails, and
the task is retried from its checkpoint. Local models (vLLM, llama.cpp) and Z.AI emit such calls often enough for
this to cost whole runs.

The fix is in Birko.Framework (`C:\Source\Birko\Framework`); file its task in that tree when this one is picked.

## Acceptance criteria

- [ ] A tool call whose arguments do not parse is returned to the model as that call's tool result, an error
      naming what failed to parse, and the run goes on
- [ ] The other tool calls of the same reply still run
- [ ] A Kobold run survives one malformed call (test with a scripted provider)

## Out of scope

- Tool calls written as plain text instead of a call (counted under TASK-288's incomplete runs)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-294` — leave empty until then._
