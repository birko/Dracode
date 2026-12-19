---
id: TASK-305
parent: STORY-061
feature: null
status: done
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

- [x] The web rules appear only when Wyrm's recommendation (or the task's agent type) names a web stack
- [x] Wyvern's JSON example for `structure` is neutral: it shows the shape, with placeholder keys, not a web layout
- [x] Tests render each prompt for a C# project and for a web project and pin the difference

## Out of scope

- Adding per-stack defaults for other languages

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `Services/WebStack.cs`: whether a project is a web one (Wyrm's languages, stack or agent types naming
   JavaScript, TypeScript, HTML, CSS, React, Angular, Vue or Svelte) or a task is (its agent type: javascript,
   typescript, react, angular, html, css), and the web file rules, one list for all three prompts.
2. Wyvern: the system prompt's "Required Tasks" keeps the README and "folders by kind"; the folder rules go in the
   user message (`FileOrganization(web)`), web rules only when Wyrm's recommendation names a web stack. The
   `structure` example uses placeholder keys.
3. Planner: the system prompt's "Default Web Project Structure" goes; the fallback (no structure from Wyvern) gives
   web rules only for a web agent type (`CreatePlanAsync`'s new `agentType`, passed by the Kobold).
4. Kobold: `AppendFileLocationGuidelines` gives the web rules, and the "never in root" line, only for a web agent type.
5. Tests: each prompt rendered for a C# and a web project, pinning the difference.

## Outcome

A C# or Python project no longer gets told where its JavaScript and CSS files go. The web file rules now live in one
place (`WebStack.FileRules`). Wyvern's analysis gets them only when Wyrm's recommendation names a web language, stack
or agent type. The planner and the Kobold get them, in their fallback when Wyvern gave no structure, only for a web
agent type. Every other project gets neutral folder rules. Both of Wyvern's `structure` examples (the analysis and
`AnalyzeProjectStructureAsync`) now show the shape with placeholder keys, so there is no web layout to copy. The
Kobold's "`.js`/`.ts`/`.css` never in root" line, which every task got even with Wyvern's structure, goes only to a
web task now.

- **Proof:** eight mutations, each undoing one part, each failed 1-3 of the 22 new tests (names in the log). Full
  suite 1716/1716.
- **Judgement calls:**
  - A general agent type (`coding`, `debug`, `documentation`) on a web project with no structure from Wyvern now gets
    the neutral rules, not the web ones. The stricter option, reading Wyrm's stack in the planner and the Kobold, would
    need it plumbed through Drake to both. That fallback runs only when Wyvern gave no structure, and the criterion
    asks for the web rules only where a web stack is named.
  - With no Wyrm recommendation, Wyvern gets the neutral rules.
  - A stack entry "Node.js" alone is not a web stack; "JavaScript" or "TypeScript" in the languages is.
- Flagged, not fixed: nothing.

## Progress log

- step 2 — picked; ranked above TASK-306 because it is the pool's only silent wrong result (a non-web project's analysis can copy the web layout), self-contained in three prompts; TASK-306 is prompt length
- step 3 — verified: holds, and one more place: the Kobold's "`.js`, `.ts`, `.css` NEVER in root" line was given
  even when Wyvern's analysis supplied a structure (outside both branches of `AppendFileLocationGuidelines`)
- step 3b — planned in the task (four files, three criteria)
- step 4 — layer: local
- step 5 — fix in Services/WebStack.cs (new), Agents/WyvernAgent.cs, Orchestrators/Wyvern.cs, Agents/KoboldPlannerAgent.cs,
  Models/Agents/Kobold.cs; tests in DraCode.KoboldLair.Tests/Agents/WebStackPromptTests.cs (22); related tests 124/124
- step 6 — seven mutations, each undoing one part of the fix, every one failed at least one test:
  M1 Wyvern's web rules always on 2/22 (`Wyverns_analysis_of_a_csharp_project…`, `Wyvern_decides…(web: False)`);
  M2 Wyvern passing web always 1/22 (`Wyvern_decides…(web: False)`); M3 the web example back 1/22
  (`Wyverns_analysis_of_a_csharp_project…`); M4 a web block back in the planner's system prompt 1/22
  (`The_planners_system_prompt…`); M5 the planner's web rules always 2/22 (`The_planners_default_rules…` csharp,
  coding); M6 the Kobold's always 3/22 (`A_kobolds_default_rules…` csharp, python; `With_wyverns_structure…` csharp);
  M7 the never-in-root line for every task 1/22 (`With_wyverns_structure…` csharp). Contract pins, not evidence:
  `A_recommendation_names_a_web_stack…`, `A_task_is_a_web_one…`, `Wyverns_system_prompt_names_no_web_folders`
  (no mutation restored those bullets; it pins their removal) and the web-side cases. Files restored, `cmp` clean
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 5 (again) — the second `structure` example, in `Wyvern.AnalyzeProjectStructureAsync` (it named `js-modules`), made
  neutral too; `Wyvern_decides_from_Wyrms_recommendation(web: False)` now checks every message Wyvern is sent; M8 (that
  example back) failed it 1/22
- step 8 — full suite 1716/1716; handed to close; outcome in status:, commit in git log
