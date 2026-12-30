---
id: TASK-382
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
findings: [SH-115, SH-116, SH-123, SH-124, SH-121, SH-122]
pr: null
github-issue: null
jira-key: null
---

# Provider records: names, edits, disabling and keys

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-115 (P2).** Two providers whose names differ only in case break every reload and the next server start.
  - Where: `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:602; DraCode.KoboldLair.Server/Api/ProvidersEndpoints.cs:UpsertAsync`
  - When: An admin adds a provider 'OpenAI' in Settings while 'openai' exists: the save answers 500, and after the next restart the provider service cannot start until the row is removed from the database by hand.
  - Needs: Providers kept in the database (a provider master key set, as compose requires)
  - Fix: Refuse a create whose name matches an existing one ignoring case (409), and have the reload tolerate and log a duplicate.
- **SH-116 (P2).** Saving a provider in web Settings wipes its extra configuration, and an Azure OpenAI endpoint cannot be kept.
  - Where: `DraCode.KoboldLair.Server/Api/ProvidersEndpoints.cs:201; DraCode.KoboldLair.Client/src providers-page.ts mapFromForm`
  - When: An admin edits any field of an imported provider, such as its display name: contextWindow and deepThinking are lost, and an Azure OpenAI provider loses its endpoint, so its calls fail.
  - Needs: Providers kept in the database (a provider master key set)
  - Fix: When dto.Configuration is null keep the stored configuration and change only baseUrl; map baseUrl to endpoint for azureopenai and offer deployment.
- **SH-123 (P2).** The Z.AI key is read from ZAI_API_KEY, while the documentation says ZHIPU_API_KEY.
  - Where: `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:839; README.md:133; docs/setup-guides/PROVIDER_SETUP.md:18,247,255; CLAUDE.md:877`
  - When: An operator sets up Z.AI from the README or the setup guide: no key is found, and validation asks for ZAI_API_KEY.
  - Needs: A Z.AI provider with its key from the environment (no database providers, or at the first import)
  - Fix: Read ZAI_API_KEY, then ZHIPU_API_KEY, and correct the documentation.
- **SH-124 (P2).** Disabling a provider does not stop agents already assigned to it, or using it as the default.
  - Where: `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:365 (ResolveConfiguredProvider), :252`
  - When: An admin disables a provider in Settings to stop its use or its spend: Wyvern, assigned to it, keeps calling it with its key.
  - Fix: Treat a disabled provider like a missing one (fall back to the default with a warning), and refuse to disable the default.
- **SH-121 (P3).** A stored API key that no configured master reads makes validation and provider listing fail with an unhandled error.
  - Where: `DraCode.KoboldLair.Server/Api/ProvidersEndpoints.cs:232; DraCode.KoboldLair/Services/ProviderConfigurationService.cs:468`
  - When: The master key was replaced without PreviousMasterKeys, and an admin presses Validate to see what is wrong: a server error instead of 'set the key again'.
  - Needs: Providers in the database and a master key replaced without keeping the old one
  - Fix: Catch CryptographicException in ValidateProvider and return false with a message to set the key again.
- **SH-122 (P3).** The import into the database drops KoboldLair:DefaultProvider, so agents without an explicit assignment stop working after a master key is first set.
  - Where: `DraCode.KoboldLair/Services/ProviderConfigurationService.cs:643 (import), :109 (log)`
  - When: A server with KoboldLair:DefaultProvider set gets its first master key: after the restart agents with no assignment cannot be created until an admin sets a default, while the log names the old default.
  - Needs: DefaultProvider set in appsettings, then a first provider master key
  - Fix: Import DefaultProvider into the __default__ row when it names an imported provider, and log EffectiveDefault().

## Acceptance criteria

- [x] SH-115 no longer happens
- [x] SH-116 no longer happens
- [x] SH-123 no longer happens
- [x] SH-124 no longer happens
- [x] SH-121 no longer happens
- [x] SH-122 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests: `ProviderConfigurationServiceDbTests`, `MissingProviderSettingTests`, `ProvidersEndpointsTests` and the browser's `settings.spec.ts`.

## Implementation plan

- **Names (SH-115):** a create or an edit under a name that differs from an existing one only in case is 409. A duplicate already stored is logged and ignored, the oldest staying, and can be deleted without touching the other.
- **Edits (SH-116):** without `configuration` the stored one stays; the address goes to `endpoint` for Azure OpenAI and `baseUrl` otherwise; `deployment` is in the view, the request and the form. An edit without `enabled` no longer enables a disabled provider.
- **Disabling (SH-124):** a disabled provider gives way to the default one for every assignment, a project's own included, and its model with it. The assignment is kept. The default cannot be disabled; when it is disabled already, the error says so.
- **Z.AI (SH-123):** `ZAI_API_KEY`, then `ZHIPU_API_KEY`; the documentation names the first.
- **Unreadable key (SH-121):** validation and the provider lists say to set the key again, and so does using the provider.
- **Default (SH-122):** imported when it names an enabled provider of the configuration; the log names the default in force.
