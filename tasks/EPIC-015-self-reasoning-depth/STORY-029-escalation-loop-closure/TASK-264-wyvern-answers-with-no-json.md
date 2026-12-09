---
id: TASK-264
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

# Wyvern's refinement and agent-type answers end on a tool call, read as "no JSON"

## Context

Found in TASK-027's live runs (2026-12-08/09): three times Wyvern answered a task refinement with
`NoChange - (not usable: the answer held no JSON)`, so the split, revision or dependency it may have meant was never applied.

TASK-204 gave Wyvern read-only tools (`list_files`, `read_file`, `search_code`, `project_decisions`) and up to
`OverseerTurns` (8) turns for its analysis. `RefineTaskAsync` (TASK-257) and `ChooseAgentTypeAsync` (TASK-258) still run
the same agent with `maxIterations: 1`: when the model looks something up first, which the system prompt invites, the run
ends on that tool call, the last assistant message holds no text, and the answer reads as unusable. Wyvern's own tool calls
are not logged, so the live log cannot show it; a test reproduces the mechanism.

## Acceptance criteria

- [x] Both questions run through the overseer's turns (`ConsultAsync`, `OverseerTurns`): a lookup first, then the JSON, is read
- [x] Their prompts say Wyvern may look things up with its read-only tools and that its last message is the JSON
- [x] An answer that still cannot be used is logged with the start of the raw reply (capped), so the next failure is diagnosable
- [x] A run that ends on a tool call after every turn stays unusable (no change applied), as today
- [x] Tests: a lookup then a split is applied; a lookup then an agent type is chosen; endless lookups are unusable

## Out of scope

- Logging every Wyvern tool call (the run telemetry's job)

## Human test plan

- [x] In a live run, a refinement where Wyvern reads a file first still applies its answer (no "held no JSON") (2026-12-09, below)

## Implementation plan

1. `Wyvern.RefineTaskAsync` and `ChooseAgentTypeAsync` ask through `WyvernAgent.ConsultAsync` (`OverseerTurns`), and
   read its last reply.
2. Both prompts carry `LookUpFirst`: it may look things up with its read-only tools; its last message is the JSON.
3. An unusable refinement answer is logged with `Wyvern.Start` (the first 400 characters, or "the turns ended on a
   lookup"); an agent-type reply that will not parse still logs and returns null through the existing catch.

## Notes

- The cause is shown by test, not by log: Wyvern's own tool calls are not logged. Reverting either question to one turn
  fails `WyvernLookupAnswerTests`.
- Tests: `WyvernLookupAnswerTests` (6). Mutations: 7, all killed.
- **Live run** (2026-12-09, throwaway daemon, pi-zai, the TASK-027 spend setup): three refinements, every one usable
  JSON, none "held no JSON"; their reasons quote the workspace ("workspace/wordcount.py exists and meets every spec
  requirement"), so Wyvern read files first. All three were no change, rightly: the work was done by then.
- Found on the way, filed as TASK-265: Wyvern's analysis failed twice on a specification line holding quotes
  (`decision "continue"`), copied unescaped into a `constraints` string.
