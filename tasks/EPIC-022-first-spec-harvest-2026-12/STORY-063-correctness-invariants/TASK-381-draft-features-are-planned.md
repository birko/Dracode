---
id: TASK-381
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
blocked: "waiting on a decision by the person: build only Ready features (and give REST features a way to become Ready), or build drafts too and correct what the tools say"
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-99]
pr: null
github-issue: null
jira-key: null
---

# Features left as drafts are planned and built

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

**Needs a decision first:** build only Ready features (and give REST features a way to become Ready), or build drafts too and correct what the tools say.

- **SH-99 (P2).** Draft features are analysed and assigned although the tools say only Ready ones are.
  - Where: `DraCode.KoboldLair/Orchestrators/Wyvern.cs:617`
  - When: Any analysis runs while a feature the person left as Draft exists.
  - Fix: Take only Ready features in Wyvern, Wyrm's context and FeaturesAwaitDecisionsAsync, and give REST features a way to Ready; or, if drafts are meant to be built, correct the tools' texts (a person's choice).

## Acceptance criteria

- [ ] SH-99 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-381` — leave empty until then._
