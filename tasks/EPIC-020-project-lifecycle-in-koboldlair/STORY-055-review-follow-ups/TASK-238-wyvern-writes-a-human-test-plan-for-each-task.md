---
id: TASK-238
parent: STORY-055
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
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

- [ ] Wyvern's analysis returns a human test plan per task (steps a person can follow), stored with the task
- [ ] The rendered plan's task files show it; a task without one says so
- [ ] Older tasks, analysed before this, keep working (no plan, said so)

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [ ] On a throwaway server with the live model, analyse a small project: its rendered tasks carry test plans a
      person could follow

## Implementation plan

_Populated by `/tasks plan TASK-238` — leave empty until then._
