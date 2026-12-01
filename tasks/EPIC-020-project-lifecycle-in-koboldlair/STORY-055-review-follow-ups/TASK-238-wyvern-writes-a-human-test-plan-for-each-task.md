---
id: TASK-238
parent: STORY-055
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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

# Wyvern writes a human test plan for each task, and the rendered plan carries it

## Context

Found at FEATURE-078's review (2026-12-01, D2): the rendered plan's tasks always read "Not written yet." under
"Human test plan" (ProjectPlanRenderer.cs); TASK-212's notes left writing them to the analysis, and nothing does.

Decided by the person: Wyvern's analysis gives each task a short human test plan, stored on the task and rendered in
the plan.

## Acceptance criteria

- [x] Wyvern's analysis returns a human test plan per task (steps a person can follow), stored with the task
- [x] The rendered plan's task files show it; a task without one says so
- [x] Older tasks, analysed before this, keep working (no plan, said so)

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] On a throwaway server with the live model, analyse a small project: its rendered tasks carry test plans a
      person could follow

## Implementation plan

1. `WyvernTask.HumanTestPlan`; Wyvern's JSON schema asks for `humanTestPlan` per task, and its rules say what a step is
   (what to run or open, what to see; never reading code).
2. The plan renderer looks each task up in the project's saved analysis (`analysis.json`) by its tag. The tracked text
   holds only "[tag] name", so the analysis is where a task's description and plan live, and no new column is needed.
   It renders the plan as `- [ ]` steps, or "Not written yet." when there is none (an analysis made before this).
3. The task's context and acceptance criteria now come from the analysis's description when it has one. Before, the
   context was only the task's name and the criteria mostly "Not recorded." (the same D2 gap). The criteria clause also
   accepts the shorter "Acceptance:" the model writes.

## Notes

- Tests: `ProjectPlanRendererTests` (a task carries its plan and description from the analysis; one without says "Not
  written yet."; the short criteria form), `WyvernQuestionsTests` (the analysis prompt asks for `humanTestPlan`). Full
  suite 875 passed.
- Human test (throwaway server, live model): a new layer-on project `word-counter` was approved through Dragon and
  analysed. Each of its 5 rendered tasks carries a plan. For example, the CLI task reads: "Run `python main.py
  missing.txt` and confirm an error mentioning the file appears on stderr and `echo $?` prints 1", plus 2 more steps.
