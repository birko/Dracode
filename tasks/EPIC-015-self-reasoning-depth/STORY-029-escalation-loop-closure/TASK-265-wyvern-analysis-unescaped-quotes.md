---
id: TASK-265
parent: STORY-029
feature: FEATURE-032
status: todo
priority: P2
assignee: agent
created: 2026-12-09
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# Wyvern's analysis fails on a specification line holding quotes

## Context

Found in TASK-264's live run (2026-12-09): the analysis of a project failed twice in a row with
`Failed to parse Wyvern analysis JSON: '"' is invalid after a value … Path: $.constraints[3]`. The specification had the
line `… and decision "continue" …`; Wyvern copied it into a `constraints` string without escaping the inner quotes, so
its JSON broke, and the project went to Failed with nothing retried. With the quotes removed, the same project analysed
at once. A person's specification will hold quotes often.

## Acceptance criteria

- [ ] An analysis whose JSON will not parse is asked again once, with the parser's error, before the project fails
- [ ] The analysis prompt says that quotes inside a JSON string are escaped
- [ ] The raw reply that would not parse is logged (capped), as TASK-264 does for refinements
- [ ] Tests: a reply with unescaped quotes then a valid one analyses; two broken replies fail as today

## Out of scope

- Repairing broken JSON by guesswork

## Human test plan

- [ ] A specification with a quoted phrase analyses on a live run

## Implementation plan

_Populated when picked._
