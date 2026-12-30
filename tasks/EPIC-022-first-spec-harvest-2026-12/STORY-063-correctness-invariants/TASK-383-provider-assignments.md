---
id: TASK-383
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-117, SH-118, SH-18, SH-61, SH-119, SH-120]
pr: null
github-issue: null
jira-key: null
---

# Choosing a provider and model for an agent

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-117 (P2).** A Kobold type override with a provider but no model gets the global Kobold model, which belongs to another provider.
  - Where: `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:229`
  - When: Kobold role set to openai with gpt-4o, and a csharp override to claude with no model: csharp Kobolds call claude with model gpt-4o, and their tasks fail.
  - Needs: A Kobold model set globally and a per-type override with no model
  - Fix: Use KoboldModel only when the override names no provider (or the same one).
- **SH-118 (P2).** user_settings set_provider with 'default' never clears a role's provider, though the tool's schema offers it.
  - Where: `DraCode.KoboldLair/Agents/Tools/UserSettingsTool.cs:159`
  - When: A person asks Dragon to put Wyvern back on the default provider: the reply is "Error setting provider: Provider '' not found" and the assignment stays.
  - Fix: Let SetProviderForAgent accept null or empty as clearing the role's provider and model.
- **SH-18 (P3).** An orchestrator's provider cannot be cleared back to the default, though the field is clearable and offers it.
  - Where: `DraCode.KoboldLair.Client/src/views/agent-providers-tab.ts:196`
  - When: An admin clears an orchestrator's provider in Settings, Agents and saves.
  - Needs: A provider master key (the tab exists only with providers kept in the database)
  - Fix: Let the endpoint and SetProviderForAgent take an empty provider as 'use the default', and send it.
- **SH-61 (P3).** update_agent_config ignores a model sent without a provider but reports success.
  - Where: `DraCode.KoboldLair.Server/Services/CommandHandlers/ProjectConfigCommandHandler.cs UpdateAgentConfigAsync`
  - When: A client sends update_agent_config over /wyvern with only a model, or with provider null.
  - Fix: Tell an absent property from a null one: set the model with the current provider, and clear both on a null provider.
- **SH-119 (P3).** user_settings cannot select a provider whose configured name has upper-case letters.
  - Where: `DraCode.KoboldLair/Agents/Tools/UserSettingsTool.cs:74`
  - When: A provider configured as 'Lan2' is chosen through Dragon: "Provider 'lan2' not found".
  - Needs: A provider whose name has upper-case letters
  - Fix: Do not lower-case the name; resolve it ignoring case to the configured spelling.
- **SH-120 (P3).** user_settings says it cleared a Kobold type override when it stored a model-only override.
  - Where: `DraCode.KoboldLair/Agents/Tools/UserSettingsTool.cs:192`
  - When: A person asks Dragon to use another model for csharp Kobolds without naming a provider.
  - Fix: Say 'Cleared' only when both provider and model are null; otherwise name the model that was set.

## Acceptance criteria

- [x] SH-117 no longer happens
- [x] SH-118 no longer happens
- [x] SH-18 no longer happens
- [x] SH-61 no longer happens
- [x] SH-119 no longer happens
- [x] SH-120 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests: `ProviderChoiceTests`, `WyvernAccessTests`, `ProvidersEndpointsTests`, `LlmUsageTrackingTests` and the browser's `settings.spec.ts`.

## Implementation plan

- **Kobold type without a model (SH-117):** the Kobolds' model counts only on the Kobolds' provider; another one uses its default model.
- **Back to the default (SH-118, SH-18):** an empty provider clears a role's provider, over REST, `/wyvern`, `user_settings` and in Settings, and the old model with it. A model given for the default provider is kept.
- **Model alone (SH-61, SH-120):** `update_agent_config` keeps what is left out and clears what is null; a model without its provider changing keeps the provider, and a changed provider without a model starts from its default one. `user_settings` says which model it set.
- **Capitals (SH-119):** a provider is found in any case and stored as configured.
- **Found on the way:** a project's Wyvern model was ignored unless a provider was set too; it counts now, as Wyrm's does.
