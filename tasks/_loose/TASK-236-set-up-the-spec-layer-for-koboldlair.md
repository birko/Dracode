---
id: TASK-236
parent: null
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-01
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Set up the spec layer for KoboldLair

## Context

Found 2026-12-01 at FEATURE-078's `/feature review`: its Gate A spec-landing check could not run, because DraCode has
no spec map (`docs/specs/.map.yml`). The person chose to record that as a carve-out on FEATURE-078 and to set the spec
layer up here, so later reviews can check that a feature's behaviour landed in the specs.

## Acceptance criteria

- [x] `/specs init` gives KoboldLair a spec map with its areas of concern (pipeline agents, Dragon and its council,
      the decision chain, the verify gate, storage, REST API, web client…)
- [x] A first `/specs regen` writes the specs, each stamped with its sources and `shaped-by` provenance
- [x] FEATURE-078's behaviour appears in the specs that cover it (`shaped-by: [FEATURE-078]`)

## Out of scope

- Re-running FEATURE-078's review; its carve-out is recorded

## Human test plan

- [ ] Read two generated specs against the code they describe: each requirement is true of the code

## Implementation plan

_Populated by `/tasks plan TASK-236` — leave empty until then._
