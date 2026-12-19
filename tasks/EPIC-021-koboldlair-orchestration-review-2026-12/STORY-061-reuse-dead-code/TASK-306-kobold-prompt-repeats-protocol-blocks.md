---
id: TASK-306
parent: STORY-061
feature: null
status: done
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

- [x] Each instruction appears once; the tool parameter lists are left to the tools
- [x] The ERROR ANALYSIS block is removed, or something reads it
- [x] The parallel and single-run prompts share one builder for the common part
- [x] A snapshot test pins the prompt, and its length for a 5-step plan is reported before and after in the notes

## Out of scope

- Enforcing the rules in code (read-before-write and the rest): that is a behaviour change, not a clean-up
- Extracting the prompt builder into its own class (TASK-311)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. Pin today's prompt for a 5-step plan (whole run and a two-step parallel batch) and record its length.
2. One `AppendPlan` for both modes: a header naming the run's steps, one shared protocol (`Kobold.PlanProtocol`), the step list, the step details through one `AppendStepDetail`.
3. Drop the duplicate `update_plan_step` lines, the `reflect` argument list, the ERROR ANALYSIS block (here and in `update_plan_step`'s retry reply) and the "mentally verify" lines.
4. Snapshot and count tests; mutations; full suite.

## Outcome

The Kobold's plan prompt is now built once for a run of the whole plan and for a parallel batch (`Kobold.AppendPlan`): a header naming the run's steps, one "Working the Plan" protocol (`Kobold.PlanProtocol`: mark each step with `update_plan_step`, failed and skipped with why, find out why a step failed before retrying, `reflect` every 3 iterations), the step list and the step details (`AppendStepDetail`). Removed: the second "you MUST call `update_plan_step`" in the same section and the third in "Your Task", the `reflect` argument list (the tool documents it), the ERROR ANALYSIS block nothing read (also from `update_plan_step`'s retry reply, same cause), the "Before marking complete, verify" checklist and the two "after writing, (mentally) verify" lines.

**Length, 5-step plan** (`KoboldPromptTests`, LF): whole run 4,597 → 3,086 characters (−33%); a two-step parallel batch 3,589 → 3,036. The batch grew in what it says (it had no failed/skipped guidance), so it shrank less.

**Proof (step 6).** Four mutations, each restored and checked with `cmp`:
- old builder back: 5/49 failed (both snapshots, both count cases, the length bound);
- ERROR ANALYSIS back in the retry reply: 1/49 (`PlanCoherenceTests.A_transient_failure_retried_is_not_checked`);
- `update_plan_step` named a second time: 2/49 (whole-run snapshot, count case `parallel: False`);
- parallel batch without the protocol: 2/49 (parallel snapshot, count case `parallel: True`).
The length test is a contract pin as much as evidence: only the old builder trips it.

**Judgement calls.**
- The ERROR ANALYSIS block was removed rather than read: nothing would act on its three fields that the model's next attempt does not already, and the retry reply still says to find the cause and change approach, in one sentence.
- The "mentally verify" lines were dropped, not turned into a tool step: "re-read the file after every write" would add a tool call per write, which TASK-306 was not asked to cost; the read-before-write and no-duplicate rules stay.
- A parallel batch's step details keep the first open step's files and the rest's descriptions, as before, now under "### Step Details".

**Flagged, not fixed.** The execution rules still tell every Kobold to keep `.js` / `.ts` import extensions consistent, whatever its language: TASK-330.

## Progress log

- step 2 — picked; ranked above TASK-312 because it costs output tokens on every Kobold error and every run reads the duplicated protocol (a live cost on the hot path), where 312 adds tool capability and 307/310/311 are structural splits; keys 1-5 otherwise even (all P2 clean-ups, self-contained)
- step 3 — verified: held as written; the same unread ERROR ANALYSIS block is in `update_plan_step`'s retry reply (UpdatePlanStepTool.cs), pulled in
- step 3b — planned: two files, 4 criteria
- step 4 — layer: local
- step 5 — fix in Kobold.cs (AppendPlan, PlanProtocol, AppendStepDetail; execution rules), UpdatePlanStepTool.cs; tests in KoboldPromptTests.cs (5) and PlanCoherenceTests; related suites 76/76; full suite 1721/1721
- step 6 — mutations: old builder 5/49, retry block 1/49, update_plan_step twice 2/49, parallel without protocol 2/49; contract pin = The_prompt_for_a_five_step_plan_is_a_third_shorter
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
