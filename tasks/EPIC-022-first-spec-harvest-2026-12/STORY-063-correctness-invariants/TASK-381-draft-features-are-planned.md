---
id: TASK-381
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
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

**Decided 2026-12-30:** drafts wait. Only Ready features are planned and built, and REST features get a way to become Ready.

- **SH-99 (P2).** Draft features are analysed and assigned although the tools say only Ready ones are.
  - Where: `DraCode.KoboldLair/Orchestrators/Wyvern.cs:617`
  - When: Any analysis runs while a feature the person left as Draft exists.
  - Fix: Take only Ready features in Wyvern, Wyrm's context and FeaturesAwaitDecisionsAsync, and give REST features a way to Ready; or, if drafts are meant to be built, correct the tools' texts (a person's choice).

## Acceptance criteria

- [x] SH-99 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

- Wyvern plans Ready features only and names the drafts as not to build; a task a reply links to a draft is unlinked, and
  an analysis with nothing but drafts to plan says so.
- Wyrm reads Ready features and hears which are drafts. An undecided decision on a draft holds nothing up.
- `POST /api/v1/projects/{id}/features/{featureId}/ready` marks a Draft feature Ready (409 for any other) and sends the
  project to analysis; the reply says when. Chat's `promote` uses the same rule.
- Approving a specification names the features left out as drafts, and the Spec tab says drafts are not built yet.
- Existing drafts nothing planned yet wait until marked.
