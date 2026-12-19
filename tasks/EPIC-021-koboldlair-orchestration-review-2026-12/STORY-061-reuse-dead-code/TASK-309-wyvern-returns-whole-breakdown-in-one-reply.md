---
id: TASK-309
parent: STORY-061
feature: null
status: done
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-41]
pr: null
github-issue: null
jira-key: null
picked-by: fix-next
---

# Wyvern returns a project's whole task breakdown as one JSON reply, which a large specification can cut

## Context

`WyvernAgent.AnalyzeSpecificationAsync` asks for structure, every area, every task (with description, acceptance
criteria, public API and a human test plan) and the requirements coverage in one JSON object. With an output limit
of 8192 tokens on OpenAI-compatible providers (TASK-295) a project of a few dozen tasks does not fit; the reply is
cut, fails to parse, and the one repair attempt (TASK-265) is asked to re-emit the same oversized content.

Not measured in the review: at what project size this happens with the models in use. Characterise first.

## Acceptance criteria

- [x] The size at which an analysis is cut is measured for the configured Wyvern model and recorded in the notes
- [x] *(n/a: not within reach for the configured model, see Measurement; the small-limit case is TASK-329)* If it is within reach of real projects: the analysis is produced in parts (structure and areas, then the
      tasks of each area), merged and validated as one analysis, with requirements coverage checked over the whole
- [x] A cut reply is recognised as cut (not as invalid JSON) and is not sent for repair as is
- [x] Otherwise: closed with the measurement as evidence

## Measurement (2026-12-19)

**Which model.** Wyvern's provider is unset (`agent_provider_settings` `wyvern` = null, `user-settings.json`
`wyvernProvider` = null). So it uses the default, `pi-zai`, whose `DefaultModel` is `glm-5.3`. Birko's
`ZAiProvider` sends `max_tokens` = 131,072 for that model.

**How it was measured.** There is no real analysis on this machine: the databases hold 0 projects, and the one old
project folder has only a specification. So the size is computed from Wyvern's own output format, not taken from a
live run. A representative task with every field the prompt asks for (a description holding target files, the
acceptance criteria quoted, the public API and constraints; a three-step human test plan) is 1,435 characters of
JSON. The structure section is about 2,500 characters, and each requirement in the coverage map about 60.

**What fits**, at 3.0–3.5 characters per token:

| Output limit | Provider (as Birko sends it) | Tasks before the reply is cut |
|---|---|---|
| 131,072 | Z.AI glm-5.3, **the configured Wyvern model** | ~260–305 |
| 65,536 | Z.AI glm-5.3-flash | ~130–150 |
| 16,384 | `OpenAiProvider` (also `pi-wedding`'s local "finstat" model) | ~30–37 |
| 8,192 | `OpenAiCompatibleProviderBase`: vLLM, SGLang, llama.cpp | ~15–18 |

**Not measured.** glm-5.3 and finstat are reasoning models. Whether their thinking tokens count against
`max_tokens` is not established here. If they do, every row shrinks by the thinking spent.

**Conclusion.** For the configured model, a cut needs a project of roughly 260 or more tasks, or 130 or more if
thinking took half the budget. That is not within reach of a real project's analysis, so the analysis is **not**
split into parts here (criterion 2 does not apply). On the 8,192 and 16,384 limits a real project is within reach.
That case is filed as TASK-329 for whoever configures Wyvern on such a provider. The cut itself is now recognised
(criterion 3), so it fails with a clear reason instead of a futile repair.

## Out of scope

- The incremental analysis of new features, which is already smaller

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `WyvernAgent`: run the analysis and the repair with `RunWithOutcomeAsync`. On `AgentRunOutcome.Truncated`,
   throw `AnalysisCutException` (an `InvalidOperationException`), whose message names the output limit and the
   characters received.
2. `Wyvern.AnalyzeProjectAsync` already rethrows an `InvalidOperationException` from the analysis without repair, so
   a cut never reaches `RepairJsonAsync`. A cut repair fails the analysis the same way. The log says "cut at the
   output limit", not "invalid JSON".
3. Tests in `WyvernCutReplyTests`, with a scripted provider whose reply stops with `max_tokens` and holds half a JSON
   object:
   - the analysis throws `AnalysisCutException`;
   - no repair call is made: the provider saw exactly one call;
   - a cut repair also throws it.
4. Spawn TASK-329 (P3): the analysis in parts for a small output limit, with this measurement as its evidence.

## Outcome

**The fix.** Wyvern's analysis and its repair now run through `WyvernAgent.JsonReplyAsync`, which reads Birko's run
outcome. A reply stopped at the output limit throws `AnalysisCutException`, which names the limit and how much
arrived. `Wyvern.AnalyzeProjectAsync` rethrows it without a repair, as it does an empty reply. Before, the half
JSON was parsed, failed as invalid JSON, and went to TASK-265's repair, which asked the same model for the same
oversized content.

**The measurement** is the Measurement section above. For the configured Wyvern model, glm-5.3 at 131,072 output
tokens, a cut needs about 260 or more tasks. So the analysis is not split into parts here, and criterion 4 closes
this task with that evidence. The size was computed from Wyvern's own output format, because no real analysis
exists on this machine. No live model run measured it, and whether reasoning tokens count against the limit is open.

**Proof (step 6).** With the cut check disabled, 3 of 4 tests in `WyvernCutReplyTests` failed. The fix-dependent
ones are `A_cut_analysis_fails_as_cut`, `A_cut_analysis_is_never_sent_for_repair` and
`A_cut_repair_fails_as_cut`. `Invalid_JSON_that_is_not_cut_is_still_repaired_once` is a contract pin for TASK-265,
not evidence for this fix.

**Judgement calls.**
- I did not run a live analysis against glm-5.3 to find the real cut point. It would cost a large model call (an
  analysis of 260 or more tasks) on the user's key. The computed table is enough to decide.
- I filed the parts split as TASK-329 (P3) and did not build it. It is real for vLLM, SGLang and llama.cpp (8,192)
  and the OpenAI provider (16,384), but no project here runs Wyvern on them.

**Flagged, not fixed.** TASK-329, the analysis in parts for providers with a small output limit.

## Progress log

- step 2 — picked; next in STORY-061 (a cut analysis fails a whole project's planning, above the prompt-size and seam tasks)
- step 3 — verified: held in mechanism (one reply; a cut reply goes to repair as invalid JSON); size measured by computation for the configured model: not within reach (~260+ tasks at glm-5.3's 131,072)
- step 3b — planned: written here (the cut detection; the parts split does not apply to the configured model)
- step 4 — layer: local
- step 5 — fix in WyvernAgent.cs (JsonReplyAsync), AnalysisCutException.cs; tests in DraCode.KoboldLair.Tests/Services/WyvernCutReplyTests.cs; 4/4 green; full suite 1693/1694, the one failure PublicAccessTests' open-access guard (TASK-315's known flake), 37/37 rerun alone
- step 5 — spawned TASK-329 (P3): the analysis in parts for a small output limit
- step 6 — cut check disabled: 3/4 failed; fix-dependent = A_cut_analysis_fails_as_cut, A_cut_analysis_is_never_sent_for_repair, A_cut_repair_fails_as_cut; contract pin = Invalid_JSON_that_is_not_cut_is_still_repaired_once; restored, cmp clean
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
