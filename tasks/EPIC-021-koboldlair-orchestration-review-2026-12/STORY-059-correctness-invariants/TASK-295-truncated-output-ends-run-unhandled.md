---
id: TASK-295
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-26]
pr: 216
github-issue: null
jira-key: null
---

# A reply cut at the output limit drops its write and ends the run with nothing said to the model

## Context

OpenAI-compatible providers send `max_tokens` 8192 (`Birko.AI.Providers/Providers/OpenAiCompatibleProviderBase.cs`,
about line 27). A `write_file` call cut by that limit is dropped (rightly: half a file is not written) and the run
ends with outcome `Truncated` (`Birko.AI/Agents/Agent.cs`, about line 419). `Kobold.cs:1489-1512` handles
`MaxIterationsReached` and not `Truncated`, so the task is left as an incomplete run, and its next run is likely to
attempt the same large write. That the repeat happens is plausible, not traced.

## Acceptance criteria

- [x] On a truncated reply the run continues with a message telling the model its output was cut and to write the
      file in parts (`write_file` then `append_to_file`)
- [x] Two truncations in a row on the same step escalate instead of looping
- [x] Test with a scripted provider: a cut `write_file` is followed by a successful write in parts

## Out of scope

- Making the output limit configurable per provider, unless it is a one-line setting

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `Kobold.ContinuePastTruncationAsync(run, maxIterations, planService, token)`: while the run ended `Truncated` and
   no question waits, continue it with `TruncationNotice` (the reply was cut, nothing in it ran; write a large file
   with `write_file` then `append_to_file`). Before continuing, drop any `tool_use` block from the cut turn (Claude's
   non-streaming parse keeps a cut call; an unanswered `tool_use` is a request the provider refuses), keeping the turn
   non-empty.
2. A second cut with no step finished since the last one raises `NeedsSplit` (`OnEscalation`, recorded on the plan
   and saved first), and the run ends as it is.
3. Called in all three run paths, after the first run or resume and after the open-steps nudge.
4. Tests (`DraCode.KoboldLair.Tests/Agents/TruncatedReplyTests.cs`), a `CodingAgent` on a scripted provider:
   a cut `write_file` followed by `write_file` + `append_to_file` writes the whole file and the step completes;
   two cuts in a row on one step raise one NeedsSplit and stop; a cut, a finished step, then a cut does not
   escalate; the cut turn's `tool_use` is gone from the conversation the next call sees.

## Outcome

**The fix.** A Kobold whose reply was cut off at the model's output limit no longer ends its run there. On every run
path, `Kobold.ContinuePastTruncationAsync` continues the run with `TruncationNotice`: the reply was cut, nothing in it
ran, so write a large file with `write_file` then `append_to_file`. Any tool call left in the cut turn is dropped first
(`WithoutCutToolCalls`), since a call with no result gets the next model call refused. A second cut with no plan step
finished since the first raises NeedsSplit through `OnEscalation`, recorded on the plan and saved first, and the run
ends as it is: Drake's escalation route splits the step rather than the task looping on the same write.

**Step 6, the mutation proof** (`TruncatedReplyTests`, 5 tests):
- No continuation: 4/5 failed — every run test (`A_cut_write_is_followed_by_the_write_in_parts_and_the_task_is_done`,
  `Two_cuts_in_a_row_on_one_step_escalate_needs_split_and_stop`, `A_cut_after_a_finished_step_is_a_new_cut_not_a_repeat`,
  `The_basic_plan_path_goes_on_after_a_cut_too`).
- Cut tool calls kept: 2/5 failed — the write-in-parts test and `A_cut_turn_left_with_nothing_keeps_a_text`.
- No escalation on the second cut: 1/5 failed — the two-cuts test.
- Progress ignored (every second cut escalates): 1/5 failed — the cut-after-a-finished-step test. (A first attempt at
  this mutation still compared a fresh count and changed nothing; it was rebuilt.)
- No test passed under every mutation, so there is no pure pin. Full suite: 1601/1601.

**Judgement calls.**
- "Two in a row on the same step" is read as "no plan step finished between the two cuts": a step's index alone does
  not say whether the model moved on. A run with no plan has no step to split: its second cut ends the run, which
  fails as a cut run (TASK-282), rather than also raising an escalation that would hold the task (changed at the
  close gate's review).
- Each continuation gets the path's full iteration budget, as the open-steps nudge (TASK-288) does. A run that keeps
  finishing steps between cuts can therefore run longer than one budget; iteration budgets are TASK-302's.
- The escalation reuses `EscalationSource.ReflectionTool`, as the coherence check does: Birko's enum has no other
  source a Kobold raises from.
- The output limit stays as it is (out of scope).

**Flagged, not fixed.**
- **Birko.AI:** Claude's non-streaming parse (`Birko.AI.Providers/Providers/ClaudeProvider.cs`, about line 148) keeps
  a tool call cut by `max_tokens`; Birko TASK-716 fixed only the streaming path. Worked around here by dropping the
  call; the fix belongs in Birko and is not yet filed there (Birko.Framework holds other uncommitted work; raised with
  the user).
- The planless path (`StartWorkingAsync`) uses the same helper and is covered by the build, not by its own test.

## Progress log

- step 2 — picked; ranked above TASK-324 because a cut reply loses the model's write and reruns into the same cut (wrong result, repeating) where TASK-324 is test coverage; TASK-294 and TASK-296 lie mostly in Birko.AI. A Kobold takes its Agent directly, so this needs no factory seam
- step 3 — verified: held, and one more piece: the cut reply's tool call is dropped by the OpenAI-style parse and Claude's streaming parse, but Claude's non-streaming parse keeps it (Birko.AI ClaudeProvider), so a continuation must drop it or the next call is refused. Basic run path (no plan) already fails a cut run (TASK-282)
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (several files, three criteria)
- step 4 — layer: local (Kobold's handling of the outcome); the Claude non-streaming parse keeping a cut call is Birko.AI's, worked around here by dropping it
- step 5 — fix in Models/Agents/Kobold.cs; tests in DraCode.KoboldLair.Tests/Agents/TruncatedReplyTests.cs; 5/5 targeted green
- step 6 — mutations: no continuation 4/5, cut calls kept 2/5, no escalation 1/5, progress ignored 1/5 failed; fix-dependent = all five tests; contract pins = none; full suite 1601/1601 before the gate narrowed escalation to runs with a plan (planless path only), then TruncatedReplyTests + KoboldRunVerdictTests 19/19
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
