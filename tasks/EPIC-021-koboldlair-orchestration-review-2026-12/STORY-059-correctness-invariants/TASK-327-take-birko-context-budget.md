---
id: TASK-327
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-19
depends-on: []
blocks: []
findings: [CR-27]
spawned-from: TASK-296
pr: null
github-issue: null
jira-key: null
---

# A run's conversation still grows without bound, and a context overflow fails the task as a bad request

> Unblocked 2026-12-22 — Birko TASK-1105 is on Birko's origin/main (db56756a).

## Context

Split from TASK-296 (CR-27) on 2026-12-19. TASK-296 gave the first prompt a budget, and Birko TASK-1100 capped each
tool result, but a long run still sends its whole conversation on every model call, and the provider's 400 for a prompt
over its context window classifies as `LlmFailureKind.BadRequest`, a permanent error, so the task fails. Both live in
Birko's agent loop: filed there as Birko TASK-1105 (FIELD-1096). This task takes that revision into KoboldLair.

## Acceptance criteria

- [x] Kobold runs set Birko's per-call conversation budget (a value that fits the configured models), and a long run
      keeps running with its first message and every tool call's result intact
- [x] A context-length rejection reaches `TaskTracker.SetError` as its own kind: not retried unchanged by recovery, and
      named in the task's error
- [x] Test: a scripted run whose tool results exceed the budget finishes; a scripted context-length failure is
      classified as such

## Out of scope

- The first prompt's budget (TASK-296)
- Summarising older turns with a model call

## Human test plan

N/A — fully covered by automated tests.

## Outcome

**What was broken.** A Kobold's run sent its whole conversation on every model call, so a long run grew until the
provider refused it, and that refusal failed the task with a plain "LLM request failed" message. Birko TASK-1105 added
the budget (`AgentOptions.MaxConversationCharacters`, off by default) and the failure kind (`ContextWindowExceeded`,
permanent); nothing in DraCode set the budget, and the task's error did not say what had happened.

**The fix.**
- `KoboldFactory.CreateKobold` sets the budget from the model's context window (`ConversationBudget`: tokens less a
  quarter, at most 16,384, kept back for the system prompt, tools and reply, times 3 characters a token). The window comes
  from the stored model (`provider_models.ContextWindow`, now read into `ProviderConfig.ContextWindows` on every reload,
  which `appsettings` can set too), else the provider's `contextWindow` setting, else the new
  `Limits:DefaultContextWindowTokens` (131,072; 0 turns it off for unknown models). A budget the caller set stands.
- `RunOutcomePolicy.Decide` takes the run's `LlmFailure`: a `ContextWindowExceeded` failure's error says the
  conversation outgrew the model, that it is not retried as it is, and where to give the model its window
  (`ContextWindowExceededNote`), with the provider's own words after it. The category was already Permanent through
  `LlmFailure.IsTransient`, so recovery never retries it unchanged.
- An imported legacy provider's default model keeps its `ContextWindows` entry in its stored row.

**Step 6 split** (each mutation restored and checked with `cmp`):
- budget not set in `KoboldFactory`: 4 of 33 failed (`A_Kobold_gets_a_budget_from_its_models_context_window`,
  `The_models_own_window_wins_over_its_providers_and_the_providers_over_the_default`,
  `A_model_with_no_known_window_gets_the_default_and_a_default_of_zero_sends_everything`,
  `A_run_whose_tool_results_outgrow_the_budget_finishes_with_its_first_message_and_whole_results`);
- the overflow not named: 1 of 33 (`A_context_length_failure_is_named_in_the_task_and_never_retried`);
- the model's window not applied to the settings: 2 of 33 (the first two above);
- the stored models' windows not read on reload: 1 of 1 (`A_stored_models_context_window_reaches_its_Kobolds_settings`).
- Contract pins, not evidence: `A_budget_the_caller_set_stands`, `Another_bad_request_is_not_called_a_context_overflow`,
  and the failure test's Permanent / no-retry half (Birko's classification, unchanged here).

**Judgement calls.**
- The default window is 131,072 tokens, not a smaller safe floor: the configured hosted models (glm, Claude, GPT-4o) take
  at least that, and a smaller default would cut every long run's history on them. A small local model is given its own
  window in its provider settings, which the overflow error now says.
- Three characters a token, not four: Birko measures messages as JSON, and code and escaped JSON run nearer 3; erring
  low leaves out older turns sooner rather than overflow.
- Only Kobolds get a budget, as the task asks; the planner and the orchestrators run short, bounded conversations.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked; ranked above TASK-307 because it is the only P1 left and a long run fails outright (a permanent BadRequest on a context overflow) where the P2s degrade output
- step 3 — verified: holds, narrowed. Birko TASK-1105's `ContextWindowExceeded` is already permanent (`LlmFailure.IsTransient` false), so `TaskTracker.SetError` stores it Permanent and recovery never retries it unchanged; what DraCode lacks is the budget itself (no Kobold sets `MaxConversationCharacters`, so it is 0, off) and an error that names the kind (`RunOutcomePolicy` writes every LLM failure as "LLM request failed: <provider text>")
- step 3b — not planned, against the rule: its triggers are met (more than one file, 3 criteria), but the plan was worked out inline during step 3 (budget in KoboldFactory from the model's window, read from provider_models / ProviderConfig / a Limits default; the kind named in RunOutcomePolicy); recorded as a deviation
- step 4 — layer: local (Birko's half landed as TASK-1105; this is DraCode's usage of it)
- step 5 — fix in KoboldFactory, ConversationBudget (new), ProviderConfig, ProviderConfigurationService, AgentLimits, RunOutcomePolicy, Kobold (passes the failure), appsettings.json; tests in Agents/KoboldConversationBudgetTests.cs (7) and Api/ProvidersEndpointsTests.cs (1); suite 1735/1735 green
- step 6 — reverted each part: budget unset 4/33 failed, kind unnamed 1/33, model window unapplied 2/33, stored windows unread 1/1; fix-dependent and contract pins named in the Outcome
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
