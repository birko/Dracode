---
id: TASK-295
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-26]
pr: null
github-issue: null
jira-key: null
---

# A reply cut at the output limit drops its write and ends the run with nothing said to the model

## Context

OpenAI-compatible providers send `max_tokens` 8192 (`Birko.AI.Providers/Providers/OpenAiCompatibleProviderBase.cs`,
about line 27). A `write_file` call cut by that limit is dropped (rightly: half a file is not written) and the run
ends with outcome `Truncated` (`Birko.AI/Agents/Agent.cs`, about line 419). `Kobold.cs:1489-1512` handles
`MaxIterationsReached` and not `Truncated`, so the task is left as an incomplete run, and its next run is likely to
attempt the same large write. That the repeat happens is plausible, not traced.

## Acceptance criteria

- [ ] On a truncated reply the run continues with a message telling the model its output was cut and to write the
      file in parts (`write_file` then `append_to_file`)
- [ ] Two truncations in a row on the same step escalate instead of looping
- [ ] Test with a scripted provider: a cut `write_file` is followed by a successful write in parts

## Out of scope

- Making the output limit configurable per provider, unless it is a one-line setting

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-295` — leave empty until then._
