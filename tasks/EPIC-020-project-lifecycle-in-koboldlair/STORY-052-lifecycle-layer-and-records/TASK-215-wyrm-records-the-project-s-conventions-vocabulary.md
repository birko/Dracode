---
id: TASK-215
parent: STORY-052
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-25
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-211]
blocks: [TASK-219]
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Wyrm records the project's conventions, vocabulary and hard-to-reverse choices

## Context

FEATURE-078 D7. Wyrm's pre-analysis already finds constraints and exclusions for one run. It records the project's
conventions, vocabulary and hard-to-reverse choices as lasting project documents, so later checks have rules.

Decisions: FEATURE-078 D7.

## Acceptance criteria

- [x] Wyrm writes the conventions, vocabulary and hard choices as lasting project documents
- [x] A later analysis reads and updates them rather than starting over

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] After Wyrm runs on a project, its conventions document lists the rules it found

## Implementation plan

Decided with the owner 2026-11-28 (all recommended answers):
- **Form:** `project-conventions.json` in the project folder (the record checks read), with `conventions.md` rendered
  from it; each record has an id, its text and the specification line it came from.
- **Updates:** keep by id, add new ones, retire with a reason, never delete.
- **Switch:** only projects with the lifecycle layer get them (TASK-211).
- **Reset:** a project reset keeps them; the next analysis updates them.

Steps:
1. Red: `ProjectConventionsTests` (first analysis with ids per kind, dropped invented or unquoted ones; keep/add/retire;
   a left-out record stays; save, render and load; applying an analysis; Wyrm's prompt carries the records only when
   asked).
2. `WyrmRecommendation.Records` / `RetiredRecords` (`ProjectRecordDraft`, `RetiredRecord`).
3. `Services/ProjectConventions.cs`: load, save + render, `Merge`, `PromptSection`, `ApplyAsync`.
4. `WyrmPreAnalysisAgent.AnalyzeSpecificationAsync(..., recordsSection)`: the records and the two output fields only
   when given.
5. `WyrmProcessingService`: on a project with the layer, passes the records and applies Wyrm's answer; otherwise drops
   any records. The reset keeps the files (noted in `ResetProjectAsync`).
6. CLAUDE.md.

## Notes

- 2026-11-28: done. Full suite 791 passed.
- Human test, a scratch harness: the real `WyrmPreAnalysisAgent` on the live model, run as the processing service runs
  it for a project with the layer, twice. Run 1 on a café-menu specification recorded CONV-1..3 (prices in integer
  cents, snake_case, standard library only), TERM-1 (dish / course) and DEC-1 (menu.json, no database), each quoting its
  line. Run 2, after the specification replaced snake_case with PEP 8 and added a docstring rule, was given the records:
  it returned CONV-1, CONV-3, TERM-1 and DEC-1 by id, two new conventions (CONV-4 PEP 8, CONV-5 docstrings), and retired
  CONV-2 with "The specification no longer contains the requirement to use snake_case …". `conventions.md` listed the
  active records by kind with their quotes and CONV-2 under Retired. Wyrm quoted the list bullets ("- All prices…"),
  so a quote's leading list marker is now stripped (pinned in the first test).
