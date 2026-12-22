---
id: TASK-330
parent: STORY-061
feature: null
status: done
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

- [x] The import-extension line reaches only a web agent type's prompt (`WebStack.IsWebAgentType`), or is removed
- [x] A test pins it present for `typescript` and absent for `csharp`

## Out of scope

- The rest of the execution rules (TASK-306 settled their wording)

## Outcome

The Kobold's execution rule "Use consistent import extensions throughout the project (all `.js` or all `.ts`, not
mixed)" now reaches only a web agent type (`WebStack.IsWebAgentType`: javascript, typescript, react, angular, html,
css), as TASK-305 did for the web file rules. `Kobold.AppendExecutionRules` became `internal static` and takes the
agent type, so a test reads the rules without a Kobold. The other import rules still reach every task.

**Proof (step 6):** with the guard removed, 2 of the 36 prompt tests failed
(`The_import_extension_rule_is_a_web_tasks_only` for `csharp` and `python`). The `typescript` and `javascript` cases
are contract pins, not evidence: they pass either way.

**Judgement call:** kept the line for web types rather than removing it; it still guides a JavaScript or TypeScript
project that mixes the two extensions.

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; the only pool task left with a failure mode (TASK-307, 310, 311 are refactors with none)
- step 3 — verified: held; `AppendExecutionRules` wrote the line for every agent type
- step 3b — not planned: one source file, 2 criteria, no feature:, no unknowns
- step 4 — layer: local
- step 5 — fix in Models/Agents/Kobold.cs; tests in Agents/WebStackPromptTests.cs; prompt tests 36/36 green
- step 6 — reverted fix: 2/36 failed; fix-dependent = The_import_extension_rule_is_a_web_tasks_only(csharp, python); contract pins = the typescript and javascript cases
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
