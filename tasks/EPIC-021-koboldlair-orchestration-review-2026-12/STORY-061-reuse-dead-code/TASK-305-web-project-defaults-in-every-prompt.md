---
id: TASK-305
parent: STORY-061
feature: null
status: in-progress
priority: P2
picked-by: fix-next
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-37]
pr: null
github-issue: null
jira-key: null
---

# Wyvern, the planner and Kobolds are given web-project file rules whatever the project's stack

## Context

Rules for an HTML/JS/CSS project are given to every project:

- `WyvernAgent`'s "Required Tasks" ("JavaScript/TypeScript → js/ or src/ (NEVER root)", "CSS → css/"), and its
  JSON example in `AnalyzeSpecificationAsync` (`js-files`, `css-files`, `components/`, `assets/images/`);
- `KoboldPlannerAgent`'s "Default Web Project Structure";
- the Kobold prompt's default placement rules (`Kobold.AppendFileLocationGuidelines`, `Kobold.cs:2356`), used when
  the analysis gave no structure.

For a C# or Python project this is text to ignore at best. At worst the example is copied: an analysis of a .NET
project whose `structure` names `js/` and `css/`. Wyrm's recommendation already says which languages and stack the
project has.

## Acceptance criteria

- [ ] The web rules appear only when Wyrm's recommendation (or the task's agent type) names a web stack
- [ ] Wyvern's JSON example for `structure` is neutral: it shows the shape, with placeholder keys, not a web layout
- [ ] Tests render each prompt for a C# project and for a web project and pin the difference

## Out of scope

- Adding per-stack defaults for other languages

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-305` — leave empty until then._

## Progress log

- step 2 — picked; ranked above TASK-306 because it is the pool's only silent wrong result (a non-web project's analysis can copy the web layout), self-contained in three prompts; TASK-306 is prompt length
