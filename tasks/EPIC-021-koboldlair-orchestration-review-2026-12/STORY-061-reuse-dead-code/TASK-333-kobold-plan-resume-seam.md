---
id: TASK-333
parent: STORY-061
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [CR-43]
pr: null
github-issue: null
jira-key: null
---

# Kobold resume: the checkpoint load, the resume message and the shutdown save in a class of their own

## Context

Filed by TASK-311, which split `Kobold.cs` along the first two of the seams the review named (CR-43): the prompt text
went to `KoboldPromptBuilder`, `RunOutcomePolicy` already stood alone (TASK-282), and the basic plan path was deleted.
`Kobold.cs` is 1,979 lines after it. This is one of the seams left.

`Kobold.LoadResumableCheckpointAsync`, `SaveStateOnShutdownAsync` and the resume message built in `RunPlanStepsAsync`
(answers not yet delivered, unheard revision notes, the specification change note, "continue from step N") decide
what a resumed run hears. They are spread through the run path, and the message is composed inline.

## Acceptance criteria

- [ ] A `PlanResume` class owns loading a resumable checkpoint, composing the resume message and the shutdown save,
      with its own tests (each resume message case, a checkpoint deleted after an LLM failure on resume)
- [ ] No behaviour change: the existing suite passes

## Out of scope

- The other seams of CR-43 (each its own task)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked at the user's request (2026-12-22: "333-335 could be done now?"), first of the three; ranked above TASK-310 by that request, not by the keys (TASK-310 is P2)
