---
id: TASK-309
parent: STORY-061
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-41]
pr: null
github-issue: null
jira-key: null
---

# Wyvern returns a project's whole task breakdown as one JSON reply, which a large specification can cut

## Context

`WyvernAgent.AnalyzeSpecificationAsync` asks for structure, every area, every task (with description, acceptance
criteria, public API and a human test plan) and the requirements coverage in one JSON object. With an output limit
of 8192 tokens on OpenAI-compatible providers (TASK-295) a project of a few dozen tasks does not fit; the reply is
cut, fails to parse, and the one repair attempt (TASK-265) is asked to re-emit the same oversized content.

Not measured in the review: at what project size this happens with the models in use. Characterise first.

## Acceptance criteria

- [ ] The size at which an analysis is cut is measured for the configured Wyvern model and recorded in the notes
- [ ] If it is within reach of real projects: the analysis is produced in parts (structure and areas, then the
      tasks of each area), merged and validated as one analysis, with requirements coverage checked over the whole
- [ ] A cut reply is recognised as cut (not as invalid JSON) and is not sent for repair as is
- [ ] Otherwise: closed with the measurement as evidence

## Out of scope

- The incremental analysis of new features, which is already smaller

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-309` — leave empty until then._
