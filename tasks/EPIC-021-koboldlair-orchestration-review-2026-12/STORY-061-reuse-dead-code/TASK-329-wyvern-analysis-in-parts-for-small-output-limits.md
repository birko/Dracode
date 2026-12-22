---
id: TASK-329
parent: STORY-061
feature: null
status: in-progress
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

- [ ] When the analysis is cut (`AnalysisCutException`), or the provider's output limit is known to be small,
      Wyvern produces the analysis in parts:
  - one reply for the structure, the areas, the constraints and the out-of-scope list;
  - then one reply per area for that area's tasks.
- [ ] The parts are merged into one `WyvernAnalysis` and validated as one. Task ids are unique across areas,
      dependencies may name another area's tasks, and requirements coverage is checked over the whole.
- [ ] A test with a scripted provider covers:
  - an analysis cut in one reply;
  - the same project produced in parts and merged;
  - a coverage gap found across the parts.

## Out of scope

- Raising Birko's `max_tokens` for the OpenAI-compatible providers. That is Birko's per-model setting, and a
  larger limit only moves the cut.
- The incremental analysis of new features, which is already smaller.

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-330 because a cut analysis fails a whole project every cycle on vLLM, SGLang, llama.cpp or OpenAI (severity), where TASK-330 is one stray prompt line; the P2s (307, 310, 311) are refactors with no failure mode
