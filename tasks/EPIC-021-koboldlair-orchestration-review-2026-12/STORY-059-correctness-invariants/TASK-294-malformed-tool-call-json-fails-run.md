---
id: TASK-294
parent: STORY-059
feature: null
status: done
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-25]
pr: null
github-issue: null
jira-key: null
picked-by: fix-next
---

# One tool call with malformed JSON arguments fails the whole run

> Unblocked 2026-12-22 — Birko TASK-1107 is on Birko's origin/main (04dc478e).

## Context

`Birko.AI/Providers/LlmProviderBase.cs` (about line 496) deserialises each tool call's arguments inside the
try that covers the whole response. Bad JSON from the model becomes `LlmResponse.Error`, the Kobold's run fails, and
the task is retried from its checkpoint. Local models (vLLM, llama.cpp) and Z.AI emit such calls often enough for
this to cost whole runs.

The fix is in Birko.Framework (`C:\Source\Birko\Framework`); file its task in that tree when this one is picked.

**Re-verified 2026-12-19 against Birko 20e07f6c, and the finding is wider than first filed.** The OpenAI-style
providers handle broken argument JSON in three ways, and none of them tells the model what went wrong:

- **The whole reply fails** (`LlmResponse.Error`, `InvalidResponse`) in `LlmProviderBase` (vLLM, SGLang and
  llama.cpp), `OpenAiProvider` and `OllamaProvider`.
- **The tool runs with empty arguments** in `ZAiProvider`, DraCode's default provider (pi-zai, glm-5.3). The tool
  then answers about a missing argument, not about the broken JSON.
- **The tool gets one `_raw` argument** in the streaming parses (`LlmProviderBase`, `ClaudeProvider`). The result
  is the same misleading answer.

The root cause is in every consumer's provider layer, and nothing in DraCode can tell a parse failure apart from an
empty call. So it is fixed upstream: Birko **TASK-1107** (FIELD-1097), filed 2026-12-19 as local commit 17503235.
Once that lands, this task:

- adds a Kobold test with a scripted provider (`KoboldLairAgentFactory.UseProviders`) whose reply holds one broken
  call and one good call;
- checks that the run goes on and that the broken call's result names the parse error.

## Acceptance criteria

- [x] A tool call whose arguments do not parse is returned to the model as that call's tool result, an error
      naming what failed to parse, and the run goes on
- [x] The other tool calls of the same reply still run
- [x] A Kobold run survives one malformed call (test with a scripted provider)

## Out of scope

- Tool calls written as plain text instead of a call (counted under TASK-288's incomplete runs)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. When Birko TASK-1107 lands, rebuild against it.
2. Add `MalformedToolCallTests` in `DraCode.KoboldLair.Tests/Agents`. A scripted provider returns a `tool_use` block
   marked unparsed, beside a good `write_file`. Check that:
   - the run does not fail;
   - the good file is written;
   - the next user message holds an error result for the broken call naming the parse error.
3. Revert-and-split: take a scratch copy of Birko without TASK-1107's agent handling and confirm the test fails.

## Outcome

**The fix is Birko TASK-1107** (04dc478e): every provider builds a tool call through `ContentBlock.ToolUse`, which marks
one whose arguments do not parse, and the agent answers it with the parser's error and the text received instead of
running it. Nothing in DraCode needed changing: a Kobold's tools run through Birko's agent loop, and no DraCode code
reads a call's arguments before that.

**This task pins it through a Kobold** (`DraCode.KoboldLair.Tests/Agents/MalformedToolCallTests.cs`). A scripted model's
reply holds a broken `write_file` call (its JSON cut off) beside a good one, built as a provider builds them:
- `A_run_survives_a_malformed_call_and_runs_the_replys_other_calls` (the plain run path);
- `A_plan_run_survives_a_malformed_call_and_finishes_its_step` (the enhanced plan path).

Each checks that the run ends Done, that the broken call's result names the JSON error and quotes the arguments sent,
that `broken.cs` is not written, and that the good call writes `store.cs`. The plan has a second step so the run goes on
to a call that carries the first reply's results: with one step, writing `store.cs` finished the plan and the run ended
before the model heard them. CLAUDE.md's Kobold section says so in one bullet.

**Proof, both mutations in the local Framework tree, each restored and checked with `cmp`:**
- the agent runs an unparsed call (`block.InputError != null` → `false`, Z.AI's old behaviour): 2 of 8 failed, both
  new tests;
- broken JSON fails the reply (`ToolUse` rethrows, the OpenAI-style paths' old behaviour): 2 of 8 failed, both new
  tests.
The 8 are the new tests, `WriteFileWithoutContentTests` and `KoboldFileToolsTests`; the other six are contract pins
here, not evidence. Plan step 3 had asked for a scratch copy of Birko; the in-place mutations reach the same code with
less machinery.

**Judgement calls.** No DraCode-side provider test: Birko TASK-1107 already pins all six provider paths, and a copy here
would test Birko twice. The other three behaviours the re-verification found are all covered by the same upstream fix.

**Flagged, not fixed:** nothing.

## Progress log

- step 2 — picked; ranked above TASK-304 (P2, prompt drift) because a model's broken tool call ends a whole Kobold run, or silently runs the tool with no arguments, on the providers DraCode uses
- step 3 — verified: rescoped: three behaviours, not one (whole reply fails on the OpenAI-style, OpenAI and Ollama paths; empty arguments on Z.AI; a `_raw` argument on the streaming paths)
- step 3b — plan written (the DraCode half: a test once the fix lands; the fix itself is upstream)
- step 4 — layer: upstream: Birko TASK-1107 (local commit 17503235); blocked
- step 9 — ended without a fix: blocked; recorded on task/TASK-294; landing
- step 0 — resumed 2026-12-22 on task/TASK-294 after the unblock (PR #246); Birko TASK-1107 (04dc478e) is in the local Framework tree
- step 5 — no fix here (upstream, Birko TASK-1107); tests in DraCode.KoboldLair.Tests/Agents/MalformedToolCallTests.cs; CLAUDE.md bullet; 2/2 green; full suite 1727/1727
- step 6 — agent runs the unparsed call: 2/8 failed; reply fails on broken JSON: 2/8 failed; fix-dependent = both MalformedToolCallTests; contract pins = WriteFileWithoutContentTests (2), KoboldFileToolsTests (4)
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
