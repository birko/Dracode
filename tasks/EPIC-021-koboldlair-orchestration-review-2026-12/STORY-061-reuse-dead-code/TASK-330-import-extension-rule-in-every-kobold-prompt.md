---
id: TASK-330
parent: STORY-061
feature: null
status: in-progress
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-19
depends-on: []
blocks: []
findings: [CR-38]
pr: null
github-issue: null
jira-key: null
---

# Every Kobold is told to keep `.js` / `.ts` import extensions consistent, whatever its language

## Context

Found while fixing TASK-306. `Kobold.AppendExecutionRules` (`Kobold.cs`, "### 3. Import Consistency") ends with
"Use consistent import extensions throughout the project (all `.js` or all `.ts`, not mixed)". It reaches every Kobold:
a C#, Python or PHP task is given a JavaScript rule. TASK-305 kept the web file rules to web agent types
(`WebStack.IsWebAgentType`); this line was outside its scope.

## Acceptance criteria

- [ ] The import-extension line reaches only a web agent type's prompt (`WebStack.IsWebAgentType`), or is removed
- [ ] A test pins it present for `typescript` and absent for `csharp`

## Out of scope

- The rest of the execution rules (TASK-306 settled their wording)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; the only pool task left with a failure mode (TASK-307, 310, 311 are refactors with none)
