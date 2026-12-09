---
id: TASK-265
parent: STORY-029
feature: FEATURE-032
status: done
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

- [x] An analysis whose JSON will not parse is asked again once, with the parser's error, before the project fails
- [x] The analysis prompt says that quotes inside a JSON string are escaped
- [x] The raw reply that would not parse is logged (capped), as TASK-264 does for refinements
- [x] Tests: a reply with unescaped quotes then a valid one analyses; two broken replies fail as today

## Out of scope

- Repairing broken JSON by guesswork

## Human test plan

- [x] A specification with a quoted phrase analyses on a live run (2026-12-09, below)

## Implementation plan

1. `WyvernAgent.RepairJsonAsync(broken, parserError)`: the same content made valid, given the parser's error and the
   escaping rule, over the overseer's turns (it may look the specification up first), extracted as the analysis is.
2. `Wyvern.AnalyzeProjectAsync`: a reply that will not deserialize is logged (`LogUnusableReply`, raw reply capped at
   2,000 characters) and repaired once; a repair holding no JSON fails with the first parser error, a repair still
   invalid fails as before.
3. The analysis prompt: "Inside a string, write a double quote as \" (a quoted phrase copied from the specification too)."

## Notes

- Repair, not a second analysis: one call that keeps the content, rather than eight turns that may plan differently.
- Tests: `WyvernAnalysisRepairTests` (7). Suite: .NET 1364/1364. Mutations: 8, all killed. One test caught a lost
  backslash in the repair prompt while writing it.
- **Live run** (2026-12-09, throwaway daemon, pi-zai): the specification that failed twice in TASK-264's run (`decision
  "continue"`) analysed first time, one task; `analysis.json` keeps the phrase with its quotes escaped. The first reply
  was valid, so the repair did not run live; the tests cover it.
