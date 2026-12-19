---
id: TASK-306
parent: STORY-061
feature: null
status: in-progress
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-38]
pr: null
picked-by: fix-next
github-issue: null
jira-key: null
---

# The Kobold prompt repeats its protocols and asks for an ERROR ANALYSIS block nothing reads

## Context

`Kobold.BuildFullPromptWithPlanAsync` (`Kobold.cs:1612` on) puts, before the task itself: "MANDATORY EXECUTION
RULES" (four sections), the integration protocol, file location guidelines, workspace state, execution insights,
module APIs, the specification, then "SELF-REFLECTION PROTOCOL" and "ERROR HANDLING PROTOCOL".

- "CRITICAL: … you MUST call `update_plan_step`" is said twice in the same section.
- The reflection protocol repeats the `reflect` tool's own parameter list (the tool documents itself, per the
  prompt conventions in CLAUDE.md).
- The "ERROR ANALYSIS:" text block is parsed by nothing; it costs output tokens on every error.
- "after writing, mentally verify" and similar are instructions no tool can check.
- The parallel-mode branch carries its own copy of the same text.

## Acceptance criteria

- [ ] Each instruction appears once; the tool parameter lists are left to the tools
- [ ] The ERROR ANALYSIS block is removed, or something reads it
- [ ] The parallel and single-run prompts share one builder for the common part
- [ ] A snapshot test pins the prompt, and its length for a 5-step plan is reported before and after in the notes

## Out of scope

- Enforcing the rules in code (read-before-write and the rest): that is a behaviour change, not a clean-up
- Extracting the prompt builder into its own class (TASK-311)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-306` — leave empty until then._

## Progress log

- step 2 — picked; ranked above TASK-312 because it costs output tokens on every Kobold error and every run reads the duplicated protocol (a live cost on the hot path), where 312 adds tool capability and 307/310/311 are structural splits; keys 1-5 otherwise even (all P2 clean-ups, self-contained)
