---
id: TASK-301
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-32]
pr: null
github-issue: null
jira-key: null
---

# update_plan_step and reflect answer a number sent as text with a raw .NET type error

## Context

`UpdatePlanStepTool.cs` (about line 122) and `ReflectionTool.cs` (about line 365) read their integer arguments with
`JsonElement.GetInt32()`. A model that sends `"3"` or `80.0`, which smaller models do, gets an exception message
about JSON value kinds instead of a result. The step is then not marked, and the model usually does not understand
what to change.

## Acceptance criteria

- [x] Both tools accept an integer, a whole-number float and a numeric string for their integer arguments
- [x] Anything else is refused with a message naming the argument and what was expected
- [x] Tests for `3`, `"3"`, `3.0` and `"three"`

## Out of scope

- The same tolerance in Birko's own tools

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `ToolArguments.ReadWholeNumber(arguments, key, out value)` (Agents/Tools): an integer, a whole-number float and
   either written as text are read; a missing value or anything else gives an error naming the argument and what was
   expected.
2. `update_plan_step`'s `step_index` and `reflect`'s `progress_percent` and `confidence_percent` read through it. `reflect`
   used to read anything it could not parse as 0, so an unreadable confidence (0, under the 30% threshold) escalated.
3. Tests for `3`, `"3"`, `3.0`, `"3.0"` and `"three"`, a missing value, and a fractional `2.5`, through both tools.

## Outcome

**The fix.** `update_plan_step` read `step_index`, and `reflect` its `progress_percent` and `confidence_percent`, with
`JsonElement.GetInt32()`, which throws on `"3"` and `3.0`: the model got a .NET message about JSON value kinds, and the
step was not marked. `reflect` also read a missing or unparseable value as 0, and a confidence of 0, under the 30%
threshold, escalated. Both now read through `ToolArguments.ReadWholeNumber`: an integer, a whole-number float and either
written as text are accepted; a missing value or anything else (`"three"`, `2.5`, `true`) is refused with
"Error: '<argument>' must be a whole number, such as 3; got <what was sent>", and nothing is recorded.

**Step 6, the mutation proof** (`NumericToolArgumentTests`, 13 cases), every mutation restored after:
- Numbers read with `GetInt32()` again: 3/13 failed — the `3.0` cases of both tools and the `2.5` refusal (it threw
  rather than answering).
- Text not read: 4/13 — the `"3"`, `" 3.0 "`, `"70"` and `"80"`/`"70.0"` cases.
- Fractions accepted: 1/13 — the `2.5` refusal.
- `reflect` going on with 0 after an unreadable confidence: 1/13 — `Reflect_refuses_an_unreadable_confidence_rather_than_reading_it_as_zero_and_escalating`.
- **Contract pins, not evidence:** the plain `3` case, the `"three"` and `true` refusals, and both missing-value tests
  passed under every mutation.

**Judgement calls.**
- `reflect`'s two percentages are required by its schema, so a missing one is refused rather than read as 0; the old
  silent 0 is the escalation the task describes.
- `2.5` is refused, not rounded: a step index or a percentage the model wrote as a fraction is a mistake it can fix.
- `ModifyPlanTool` reads no integer argument; nothing else in KoboldLair's tools used `GetInt32()` on an argument.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked; ranked above TASK-303 because it is reachable on the default path from any model that sends a number as text (smaller models do), and in `reflect` an unreadable confidence silently reads as 0 and escalates, where TASK-303 needs parallel mode, off by default
- step 3 — verified: held, and worse in `reflect`: `UpdatePlanStepTool` reads `step_index` with `JsonElement.GetInt32()`, which throws on `"3"` and `3.0`; `ReflectionTool.ParseInt` throws on the same, and returns 0 for a missing or unparseable value, which is a confidence under the escalation threshold
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (three files, three criteria)
- step 4 — layer: local
- step 5 — fix in Agents/Tools/ToolArguments.cs (new), UpdatePlanStepTool.cs, ReflectionTool.cs; tests in DraCode.KoboldLair.Tests/Agents/NumericToolArgumentTests.cs; 13/13 targeted green, ReflectionStallTests and PlanToolIsolationTests green
- step 6 — mutations: GetInt32 3/13; no text 4/13; fractions taken 1/13; reflect reads 0 1/13; fix-dependent = the 3.0, text, 2.5 and unreadable-confidence cases; contract pins = the plain 3, "three", true and missing-value cases; full suite 1652/1652
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
