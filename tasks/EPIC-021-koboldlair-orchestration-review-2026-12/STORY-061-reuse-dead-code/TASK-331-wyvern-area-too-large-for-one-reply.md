---
id: TASK-331
parent: STORY-061
feature: null
status: in-progress
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [CR-41]
spawned-from: TASK-329
pr: null
github-issue: null
jira-key: null
---

# An area whose tasks do not fit one reply still fails an analysis made in parts

## Context

Spawned from TASK-329 on 2026-12-22. TASK-329 makes a cut analysis in parts: an outline, then one reply per area
(`WyvernAgent.AnalyzeAreaAsync`). An area's reply that is itself cut at the output limit fails the analysis as
`AnalysisCutException`, logged with the area's name, and the next cycle fails the same way. At 8,192 output tokens
(vLLM, SGLang, llama.cpp) one reply holds about 15 tasks (TASK-309's measure), so an area of more than about 15 tasks
on those providers still stops its project.

## Acceptance criteria

- [ ] An area's reply cut at the output limit is produced in smaller parts (for example the area's outline split into
      sub-scopes, or its tasks asked for in batches given the ones written), merged as TASK-329's parts are
- [ ] Ids stay unique and dependencies within the area hold across its parts
- [ ] Test: a scripted provider cuts one area's reply; the analysis still completes with that area's tasks

## Out of scope

- Raising Birko's `max_tokens` per model (Birko's setting; it only moves the cut)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-330 because an area too large for one reply fails its project's whole analysis on every cycle (no tasks at all), while TASK-330 adds one irrelevant line to some Kobold prompts
