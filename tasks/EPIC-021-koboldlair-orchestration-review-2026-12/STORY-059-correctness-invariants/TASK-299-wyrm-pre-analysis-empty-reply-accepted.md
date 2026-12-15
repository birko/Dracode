---
id: TASK-299
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-30]
pr: null
github-issue: null
jira-key: null
---

# Wyrm's pre-analysis accepts an empty or broken reply as a recommendation with no constraints

## Context

`WyrmPreAnalysisAgent.AnalyzeSpecificationAsync` (`Agents/WyrmPreAnalysisAgent.cs`, end of the method) replaces an
empty reply with `"{}"` and returns it. Downstream that is a recommendation with no constraints, no out-of-scope
list and no verification steps, and the project moves on to Wyvern as if analysed. Wyvern, by contrast, throws on
an empty reply and asks once for a JSON repair (`WyvernAgent.RepairJsonAsync`, TASK-265). Wyrm's constraints are
what Kobolds are held to, so losing them silently is the costly direction.

## Acceptance criteria

- [ ] An empty reply fails the pre-analysis (the project stays New and is retried), never `{}`
- [ ] A reply that is not valid JSON is asked to be repaired once with the parser's error, as Wyvern's is
- [ ] A recommendation with an empty `AnalysisSummary` is treated as unusable
- [ ] Tests for the three cases

## Out of scope

- Moving the JSON schema or the agent-type list (TASK-304)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-299` — leave empty until then._
