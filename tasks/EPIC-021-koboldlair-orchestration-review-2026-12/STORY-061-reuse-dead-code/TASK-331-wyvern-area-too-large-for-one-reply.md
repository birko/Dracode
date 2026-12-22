---
id: TASK-331
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [CR-41]
spawned-from: TASK-329
pr: null
github-issue: null
jira-key: null
---

# An area whose tasks do not fit one reply still fails an analysis made in parts

## Context

Spawned from TASK-329 on 2026-12-22. TASK-329 makes a cut analysis in parts: an outline, then one reply per area
(`WyvernAgent.AnalyzeAreaAsync`). An area's reply that is itself cut at the output limit fails the analysis as
`AnalysisCutException`, logged with the area's name, and the next cycle fails the same way. At 8,192 output tokens
(vLLM, SGLang, llama.cpp) one reply holds about 15 tasks (TASK-309's measure), so an area of more than about 15 tasks
on those providers still stops its project.

## Acceptance criteria

- [x] An area's reply cut at the output limit is produced in smaller parts (for example the area's outline split into
      sub-scopes, or its tasks asked for in batches given the ones written), merged as TASK-329's parts are
- [x] Ids stay unique and dependencies within the area hold across its parts
- [x] Test: a scripted provider cuts one area's reply; the analysis still completes with that area's tasks

## Out of scope

- Raising Birko's `max_tokens` per model (Birko's setting; it only moves the cut)
- The reply for requirements no area covered (`AnalyzeGapsAsync`) is not batched: it asks only for the few
  requirements the areas left out, so it stays small; a cut one still fails as cut

## Implementation plan

1. `WyvernAgent.AnalyzeAreaAsync` gains `batchSize`: with it, the prompt asks for at most that many of the area's tasks
   not written yet and a `more` flag (`AreaTasksPart.More`).
2. `Wyvern.AnalyzeInPartsAsync` catches an area's cut and calls `AnalyzeAreaInBatchesAsync`: batches of 8, halved on a
   cut down to 2, each merged through `WyvernAnalysisParts.Add` and given every task written so far; ends on
   `more: false`, an empty batch, a batch repeating written tasks, or 25 batches.
3. Tests in `WyvernAnalysisInPartsTests`; CLAUDE.md's Wyvern bullet.

## Outcome

An area whose tasks do not fit one reply is now written in batches instead of failing the analysis. Each batch asks for
at most 8 of the area's tasks not written yet and is given every task written so far, the area's earlier batches
included, so it can depend on them and does not repeat them; the reply says in `more` whether the area has tasks left.
Each batch is merged as an area's reply is (`WyvernAnalysisParts.Add`), so ids stay unique and the batch's own
dependencies follow a rename. A batch cut again is asked at half the size, down to 2; one cut at 2 still fails as cut.

**Proof (step 6), mutations over the 97 Wyvern tests, each restored and checked with `cmp`:**
- the cut area not batched (rethrown): 4/97 failed;
- the batches not given the tasks written: 2/97 (`An_area_cut_on_its_own_is_written_in_batches_given_its_earlier_tasks`,
  `A_batch_still_cut_is_asked_again_smaller`);
- a cut batch not asked smaller: 2/97 (`A_batch_still_cut_is_asked_again_smaller`,
  `An_area_cut_even_at_the_smallest_batch_fails_as_cut`);
- `more` ignored: 1/97 (`An_area_cut_on_its_own_is_written_in_batches_given_its_earlier_tasks`);
- a batch repeating written tasks merged: 1/97 (`A_batch_writing_only_tasks_already_written_ends_the_area`).
Contract pins, not evidence: `An_analysis_that_fits_one_reply_is_not_made_in_parts` and the TASK-329 tests, which pass
with or without this fix.

**Judgement calls.**
- Batches over splitting the area into sub-scopes: a sub-scope split needs one more planning reply and can itself
  misjudge the size; a batch asks for a bounded count, so its size is known before it is written.
- A model that keeps saying `more` is bounded twice (a batch of only repeated tasks ends the area, and 25 batches end
  it with a warning) rather than failing the analysis: the tasks written stand, and the requirement check and gap reply
  still run over them.
- The gap reply is not batched (Out of scope says why).

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-330 because an area too large for one reply fails its project's whole analysis on every cycle (no tasks at all), while TASK-330 adds one irrelevant line to some Kobold prompts
- step 3 — verified: held; an area's reply cut at the output limit is rethrown by `AnalyzeInPartsAsync`
- step 3b — planned: inline (two files and the tests, 3 criteria); plan in the task
- step 4 — layer: local
- step 5 — fix in Agents/WyvernAgent.cs, Models/Agents/WyvernAnalysisParts.cs, Orchestrators/Wyvern.cs; tests in Services/WyvernAnalysisInPartsTests.cs (4 new, 1 replaced); Wyvern tests 97/97 green
- step 6 — mutations: not batched 4/97, no written tasks 2/97, no halving 2/97, more ignored 1/97, repeats merged 1/97; contract pins = the TASK-329 tests
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
