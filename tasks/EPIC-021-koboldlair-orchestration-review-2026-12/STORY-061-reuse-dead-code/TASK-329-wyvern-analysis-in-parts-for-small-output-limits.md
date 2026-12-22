---
id: TASK-329
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-19
depends-on: []
blocks: []
findings: [CR-41]
spawned-from: TASK-309
pr: null
github-issue: null
jira-key: null
---

# On a provider with a small output limit, Wyvern's one-reply analysis is cut at a real project's size

## Context

Spawned from TASK-309 on 2026-12-19. TASK-309 measured, by computation from Wyvern's output format, how many tasks
fit in one analysis reply:
- a representative task is about 410–480 tokens;
- the structure is about 2,500 characters;
- each requirement in the coverage map is about 60 characters.

| Output limit | Provider (as Birko sends it) | Tasks before the cut |
|---|---|---|
| 131,072 | Z.AI glm-5.3 (the configured Wyvern model) | ~260–305 |
| 16,384 | `OpenAiProvider` | ~30–37 |
| 8,192 | `OpenAiCompatibleProviderBase`: vLLM, SGLang, llama.cpp | ~15–18 |

The configured model is far from the limit, so TASK-309 only made a cut fail clearly (`AnalysisCutException`, never
repaired). A project that runs Wyvern on vLLM, SGLang or llama.cpp, or on the OpenAI provider, reaches the limit at a
few dozen tasks, and its analysis then fails every cycle.

Reasoning models may spend part of `max_tokens` on thinking. TASK-309 did not establish whether they do, so the real
numbers may be lower.

## Acceptance criteria

- [x] When the analysis is cut (`AnalysisCutException`), Wyvern produces the analysis in parts, and the project's
      later analyses start in parts (rescoped 2026-12-22, step 3: no provider exposes its output limit, Birko's
      `max_tokens` is fixed inside each provider, so "known to be small" cannot be read from DraCode):
  - one reply for the structure, the areas, the constraints and the out-of-scope list;
  - then one reply per area for that area's tasks.
- [x] The parts are merged into one `WyvernAnalysis` and validated as one. Task ids are unique across areas,
      dependencies may name another area's tasks, and requirements coverage is checked over the whole.
- [x] A test with a scripted provider covers:
  - an analysis cut in one reply;
  - the same project produced in parts and merged;
  - a coverage gap found across the parts.

## Out of scope

- Raising Birko's `max_tokens` for the OpenAI-compatible providers. That is Birko's per-model setting, and a
  larger limit only moves the cut.
- The incremental analysis of new features, which is already smaller.
- An area whose own tasks do not fit one reply: TASK-331

## Human test plan

N/A — fully covered by automated tests.

## Outcome

**What was broken.** Wyvern wrote a project's whole task breakdown as one reply. On a provider with a small output limit
(vLLM, SGLang and llama.cpp send 8,192 tokens, about 15 tasks; OpenAI 16,384, about 30) a real project's reply is cut,
and since TASK-309 a cut fails the analysis, so the project failed every cycle.

**The fix.**
- A cut analysis (`AnalysisCutException`) is made in parts (`Wyvern.AnalyzeInPartsAsync`):
  - `WyvernAgent.AnalyzeOutlineAsync`: the structure, constraints, out of scope, the areas each with a scope, the
    specification's requirements, and any questions (returned as the one reply's are, no tasks written);
  - `AnalyzeAreaAsync`, one reply per area, given the plan and the tasks the earlier areas wrote (to depend on, never
    to reuse);
  - `AnalyzeGapsAsync`, one more reply for the requirements no task covers.
- `WyvernAnalysisParts` merges the parts. An id another area already used is renamed (`id-2`), and the part's own
  dependencies and coverage follow the rename. Coverage is matched by requirement name whatever its case, and an entry
  naming no task of the whole counts as uncovered. This is the first coverage check anywhere: the one reply's coverage
  map was never checked.
- Each part not valid JSON is repaired once, as the one reply is (TASK-265). A part still cut fails as cut, naming the
  area.
- The Wyvern keeps `AnalyzesInParts`, so the project's later analyses skip the reply that cannot fit.
- The task JSON shape, the pure-JSON rule and the look-up paragraph are shared by the one reply and the parts (one
  schema).

**Step 6 split** (each mutation restored and checked with `cmp`), over the Wyvern tests (93):
- the cut not answered in parts: 4 failed (`A_cut_analysis_is_made_in_parts_and_merged_as_one`,
  `A_requirement_no_area_covered_gets_its_tasks_and_the_coverage_is_the_wholes`,
  `A_project_once_cut_starts_its_next_analysis_in_parts`, `WyvernCutReplyTests.A_cut_analysis_is_never_sent_for_repair`);
- ids not made unique: 1 (`A_cut_analysis_is_made_in_parts_and_merged_as_one`);
- no reply for uncovered requirements: 2 (the first two above);
- in parts not remembered: 2 (`A_cut_analysis_is_made_in_parts_and_merged_as_one`,
  `A_project_once_cut_starts_its_next_analysis_in_parts`);
- the earlier areas' tasks not given: 1 (`A_cut_analysis_is_made_in_parts_and_merged_as_one`);
- the outline's questions ignored: 1 of 7 (`An_outline_that_asks_returns_its_questions_and_writes_no_areas`).
- Contract pins, not evidence: `An_analysis_that_fits_one_reply_is_not_made_in_parts`,
  `An_area_still_cut_on_its_own_fails_as_cut`, `A_coverage_entry_naming_no_task_of_the_whole_is_uncovered`.
- `WyvernCutReplyTests.A_cut_analysis_is_never_sent_for_repair` changed: a cut now leads to the outline, so it checks
  that no repair prompt is sent, rather than that the analysis stops after one call.

**Judgement calls.**
- **Trigger: the cut only.** "Known to be small" was rescoped in step 3, as nothing exposes a provider's output limit.
  The cost is one wasted call per project per server start, after which `AnalyzesInParts` holds.
- **Memory, not storage.** `AnalyzesInParts` lives in the Wyvern, not in the project row: a restart spends one cut call
  to learn it again, which kept a schema change out of this task.
- **One gap reply.** It is not a loop: a requirement still uncovered after it is logged by name, and the analysis goes
  on, as the one reply's unchecked coverage always did.

**Flagged, not fixed.** An area whose own tasks do not fit one reply still fails the analysis: TASK-331.

## Progress log

- step 2 — picked; ranked above TASK-330 because a cut analysis fails a whole project every cycle on vLLM, SGLang, llama.cpp or OpenAI (severity), where TASK-330 is one stray prompt line; the P2s (307, 310, 311) are refactors with no failure mode
- step 3 — verified: holds; rescoped one criterion. A cut reply throws `AnalysisCutException` out of `Wyvern.AnalyzeProjectAsync` (TASK-309), so the project fails every cycle; but "the provider's output limit is known to be small" is not knowable here (`ILlmProvider` carries no output limit; each Birko provider fixes `max_tokens` itself), so the trigger is the cut, remembered by the Wyvern so a project's later analyses start in parts. Requirements coverage is checked nowhere today, so the parts path brings the first check
- step 3b — planned inline: outline reply (structure, areas with scope, constraints, out of scope, the requirement names, questions), one reply per area given the tasks already written, merged with ids made unique; uncovered requirements get one gap reply; each part repaired once like the single reply
- step 4 — layer: local (Wyvern's own prompting; the output limit itself is Birko's and out of scope)
- step 5 — fix in WyvernAgent (outline, area and gap prompts; one task shape), Wyvern (AnalyzeInPartsAsync, ParsePartAsync, AnalyzesInParts), WyvernAnalysisParts (new: the part models and the merge); tests in Services/WyvernAnalysisInPartsTests.cs (7), WyvernCutReplyTests adjusted; suite 1742/1742 green
- step 6 — reverted each part: 4, 1, 2, 2, 1 of 93 and 1 of 7 failed; fix-dependent and contract pins named in the Outcome; spawned TASK-331 (an area too large for one reply)
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
