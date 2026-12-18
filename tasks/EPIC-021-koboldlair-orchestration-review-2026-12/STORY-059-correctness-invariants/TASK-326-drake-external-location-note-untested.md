---
id: TASK-326
parent: STORY-059
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Which external-location note a Drake gives its Kobolds has no test

## Context

Spawned from TASK-324, which made it testable. TASK-300 had Drake tell Kobolds of a project with external paths to
confirm a new location with `ask_human` on plan runs and not to create one without (`Drake.ExternalLocationNote`,
chosen in the summon path by `_planningEnabled && _planService != null && _plannerAgent != null`). The note's text is
tested; the Drake-side choice is one line covered only by the build, since no test could summon a Kobold through a
Drake on a scripted model. `KoboldLairAgentFactory.UseProviders` (TASK-324) now lets one.

## Acceptance criteria

- [ ] A Drake with planning on, for an imported project (`IsExistingProject`), hands its Kobold a specification
      context naming `ask_human`; with planning off, the note that forbids the new location
- [ ] The test fails with the choice inverted

## Out of scope

- The note's wording (TASK-300)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-326` — leave empty until then._
