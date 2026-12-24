---
area: model-providers
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Api/ProvidersEndpoints.cs
  - DraCode.KoboldLair.Server/Services/CommandHandlers/ProviderCommandHandler.cs
  - DraCode.KoboldLair/Agents/AgentFactory.cs
  - DraCode.KoboldLair/Agents/Tools/UserSettingsTool.cs
  - DraCode.KoboldLair/Data/Entities/AgentProviderSettingEntity.cs
  - DraCode.KoboldLair/Data/Entities/ProviderConfigEntity.cs
  - DraCode.KoboldLair/Data/Entities/ProviderModelEntity.cs
  - DraCode.KoboldLair/Data/Repositories/Sql/SqlProviderConfigRepository.cs
  - DraCode.KoboldLair/Models/Configuration/KoboldAgentTypeProviderSettings.cs
  - DraCode.KoboldLair/Models/Configuration/ProviderConfig.cs
  - DraCode.KoboldLair/Models/Configuration/UserSettings.cs
  - DraCode.KoboldLair/Security/ProviderKeyProtection.cs
  - DraCode.KoboldLair/Services/ProviderConfigurationService.cs
shaped-by: [FEATURE-026]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Model providers

## Purpose

This capability decides which language model service each agent talks to, with which model, address and API key. An administrator manages providers, their models and the agent assignments; every part of KoboldLair that calls a model (Dragon and its council, Wyrm, Wyvern, Drake, the planner and the Kobolds) asks here for its settings. It also keeps provider API keys encrypted in the database and gives usage tracking the provider's configured name.

## Requirements

### Requirement: Two configuration modes

The system SHALL keep providers, models, agent assignments and API keys in the database when a master key is set, and SHALL otherwise read providers from `KoboldLair:Providers`, assignments from the user settings file and keys from the environment. The master key is `KoboldLair:ProviderConfig:MasterKey`, or `KOBOLDLAIR_MASTER_KEY` when that setting is absent.

#### Scenario: Master key set

- **Given** `KOBOLDLAIR_MASTER_KEY` holds a value and `KoboldLair:ProviderConfig:MasterKey` is absent
- **When** the server starts
- **Then** provider configuration is read from the database

#### Scenario: No master key

- **Given** neither the setting nor the environment variable is set
- **When** the server starts
- **Then** the providers are those listed under `KoboldLair:Providers`

### Requirement: One-time import into an empty database

In database mode the system SHALL, when no provider is stored at startup, import the configured providers, each provider's default model as a model entry, their API keys (encrypted) and the assignments in the user settings file. Once a provider is stored, later starts SHALL ignore those sources.

#### Scenario: First start with a master key

- **Given** an empty provider table and a provider `openai` with default model `gpt-4o` under `KoboldLair:Providers`
- **When** the server starts
- **Then** `openai` is stored with one model, `gpt-4o`

#### Scenario: Later start

- **Given** at least one stored provider
- **When** `KoboldLair:Providers` is changed and the server restarts
- **Then** the stored providers are unchanged

### Requirement: Source of an imported key

On import the system SHALL take a provider's API key from `apiKey` in its configuration, or, when that is blank and the provider requires a key, from its environment variable. The plain key SHALL NOT be stored in the provider's saved configuration.

#### Scenario: Key in both places

- **Given** an `openai` provider with `apiKey` set in its configuration and `OPENAI_API_KEY` also set
- **When** it is imported
- **Then** the configuration's key is stored encrypted, and `apiKey` is absent from the saved configuration

### Requirement: No default provider after an import

The system SHALL read the default provider in database mode only from the choice stored there, and SHALL NOT import `KoboldLair:DefaultProvider`. Until one is chosen, an agent with no provider assigned has no usable settings.

#### Scenario: Fresh import with a configured default

- **Given** `KoboldLair:DefaultProvider` is `openai`, and the providers were just imported with no user settings
- **When** an admin reads `GET /api/v1/providers/default`
- **Then** `defaultProvider` is an empty string
- **And** resolving settings for Dragon fails with an error saying neither its provider nor the default is configured

### Requirement: Where the admin provider routes exist

The system SHALL serve the `/api/v1/providers` routes only when token sign-in is on and a master key is set, and SHALL require the `manage_config` permission on every one of them.

#### Scenario: No master key

- **Given** a server with token sign-in and no master key
- **When** an admin requests `GET /api/v1/providers`
- **Then** no provider route answers it

#### Scenario: Caller without the permission

- **Given** a signed-in caller without `manage_config`
- **When** the caller requests `GET /api/v1/providers`
- **Then** the reply is 403

### Requirement: Listing providers never shows a key

The system SHALL return each provider's name, display name, type, enabled state, base URL, key requirement, default model, compatible agents and models, with `hasKey` saying only whether an API key is stored. The key, plain or encrypted, and the provider's extra configuration values SHALL NOT be returned.

#### Scenario: Provider with a key

- **Given** a stored provider `claude` with an API key
- **When** an admin requests `GET /api/v1/providers/claude`
- **Then** the reply has `hasKey: true` and no key value

#### Scenario: Unknown provider

- **Given** no provider named `nope`
- **When** an admin requests `GET /api/v1/providers/nope`
- **Then** the reply is 404

### Requirement: Creating or updating a provider

The system SHALL create or replace a provider's details through `POST /api/v1/providers` or `PUT /api/v1/providers/{name}`, where the name in the route wins over the body. Name and type are required. An omitted `enabled` or `requiresApiKey` becomes true, and omitted compatible agents become an empty list.

#### Scenario: Create with defaults

- **Given** no provider named `lan2`
- **When** an admin posts name `lan2` and type `vllm`
- **Then** the reply is 200, and the provider is enabled, requires a key and serves no agent role

#### Scenario: Missing type

- **Given** an admin
- **When** the request has a name and no type
- **Then** the reply is 400 with "name and type are required"

### Requirement: An update keeps the stored key

The system SHALL keep a provider's stored API key when its details are updated.

#### Scenario: Edit the base URL

- **Given** provider `openai` with a stored key
- **When** an admin sends `PUT /api/v1/providers/openai` with a new base URL
- **Then** the base URL changes and `hasKey` stays true

### Requirement: An update replaces the extra configuration

The system SHALL replace the provider's whole extra configuration on every create or update, with the `configuration` sent plus the base URL as `baseUrl`. Values not sent again are lost.

#### Scenario: Update without configuration

- **Given** a stored provider whose configuration holds `contextWindow`
- **When** an admin updates it without a `configuration` field
- **Then** `contextWindow` is no longer in its configuration

### Requirement: Setting an API key

The system SHALL set a provider's API key only through `PATCH /api/v1/providers/{name}/key`, answering 204. An empty or null key SHALL clear the stored one.

#### Scenario: Clear a key

- **Given** provider `openai` with a stored key
- **When** an admin sends `{ "apiKey": null }`
- **Then** the reply is 204 and `hasKey` becomes false

#### Scenario: Unknown provider

- **Given** no provider named `nope`
- **When** an admin sends a key for it
- **Then** the reply is 404

### Requirement: Deleting a provider clears what names it

The system SHALL delete a provider with its models and clear the provider and model of every agent assignment that names it, removing per-type Kobold overrides that name it, and answer 204.

#### Scenario: Provider in use

- **Given** Wyvern and the `csharp` Kobold override both name `lan2`, which is not the default
- **When** an admin sends `DELETE /api/v1/providers/lan2`
- **Then** the reply is 204, Wyvern has no assigned provider and the `csharp` override is gone

### Requirement: The default provider cannot be deleted

The system SHALL refuse to delete the default provider with 409 and a message asking for another default first.

#### Scenario: Delete the default

- **Given** `openai` is the default provider
- **When** an admin sends `DELETE /api/v1/providers/openai`
- **Then** the reply is 409 and the provider remains

### Requirement: Managing a provider's models

The system SHALL add or update a model by its id through `POST /api/v1/providers/{name}/models`, and remove one with `DELETE /api/v1/providers/{name}/models/{modelId}`. Omitted fields default to enabled, sort order 0, no reasoning and context window 0 (unspecified). Models are listed by sort order.

#### Scenario: Add a model

- **Given** a stored provider `openai`
- **When** an admin posts `modelId` `gpt-4o` alone
- **Then** the reply is 200 and the model is listed as enabled with context window 0

#### Scenario: No model id

- **Given** a stored provider `openai`
- **When** an admin posts a blank `modelId`
- **Then** the reply is 400 with "modelId is required"

#### Scenario: Remove a model that is not there

- **Given** no model `x` on `openai`
- **When** an admin deletes it
- **Then** the reply is 204

### Requirement: The model list does not limit the model used

The system SHALL accept any model name as a provider's default model or as an agent's model, whether or not it is in the provider's model list or enabled there.

#### Scenario: Unlisted model

- **Given** provider `openai` with only `gpt-4o` listed
- **When** an admin assigns `openai` to Dragon with model `gpt-x`
- **Then** the assignment is accepted and Dragon's settings name `gpt-x`

### Requirement: Changes apply without a restart

The system SHALL use a change to providers, keys, models or assignments the next time provider settings are read, without a server restart, and changes stored in the database SHALL survive a restart.

#### Scenario: New default model

- **Given** a running server in database mode
- **When** an admin changes a provider's default model
- **Then** the next agent whose settings are read for that provider, with no model override, uses the new model

### Requirement: Choosing the default provider

The system SHALL let an admin set the default provider with `PUT /api/v1/providers/default`, accepting only a stored, enabled provider, and answer 204.

#### Scenario: Disabled provider

- **Given** provider `gemini` is disabled
- **When** an admin sets it as the default
- **Then** the reply is 400 with "Provider 'gemini' is not enabled"

#### Scenario: Enabled provider

- **Given** provider `openai` is enabled
- **When** an admin sets it as the default
- **Then** the reply is 204, and `GET /api/v1/providers/default` returns `openai`

### Requirement: Assigning a provider to an agent role

The system SHALL assign a provider and optional model to `dragon`, `wyrm`, `wyvern` or `kobold`, only when the provider exists, is enabled and lists that role or `all` among its compatible agents. Omitting the model clears the role's earlier model.

#### Scenario: Valid assignment

- **Given** an enabled provider `claude` that serves `all`
- **When** an admin sends `PUT /api/v1/providers/settings/agent` with agent type `dragon` and provider `claude`
- **Then** the reply is 204

#### Scenario: Incompatible provider

- **Given** an enabled provider `ollama` that serves only `kobold`
- **When** an admin assigns it to `dragon`
- **Then** the reply is 400 with "Provider 'ollama' is not compatible with 'dragon'"

### Requirement: Overrides per Kobold type

The system SHALL let a provider, a model or both be set for one Kobold agent type with `PUT /api/v1/providers/settings/kobold`; a named provider must exist and be enabled, but its compatible agents are not checked. Sending neither removes the override.

#### Scenario: Remove an override

- **Given** an override for `csharp`
- **When** an admin sends agent type `csharp` with no provider and no model
- **Then** the reply is 204 and the override is gone

#### Scenario: Unknown provider

- **Given** no provider named `nope`
- **When** an admin sets it for `csharp`
- **Then** the reply is 400 with "Provider 'nope' not found"

### Requirement: Listing assignable Kobold types

The system SHALL list at `GET /api/v1/providers/agent-types` the registered agent types an override can name, sorted, leaving out `dragon`, `wyvern`, `wyrm` and `kobold`.

#### Scenario: Read the list

- **Given** an admin on a server in database mode
- **When** the list is requested
- **Then** it contains `csharp` and `python` and does not contain `dragon`

### Requirement: Which provider an agent uses

The system SHALL use the provider assigned to an agent role, else the default provider. For a Kobold it SHALL use the provider of its agent type's override, else the `kobold` role's provider, else the default provider.

#### Scenario: Override wins

- **Given** the `kobold` role uses `openai` and the `csharp` override names `claude`
- **When** settings are read for a `csharp` Kobold and a `python` Kobold
- **Then** the first gets `claude` and the second gets `openai`

### Requirement: Which model an agent uses

The system SHALL use the model assigned to an agent role, else its provider's default model. For a Kobold it SHALL use the model of its type's override, else the model of the `kobold` role, else the provider's default model, even when the override's provider differs from the role's.

#### Scenario: Override without a model

- **Given** the `kobold` role is `openai` with model `gpt-4o`, and the `csharp` override names `claude` with no model
- **When** settings are read for a `csharp` Kobold
- **Then** they name provider `claude` with model `gpt-4o`

### Requirement: An assignment to a missing provider

The system SHALL use the default provider and its default model, with a logged warning, when an assignment names a provider that no longer exists. When the default does not exist either, it SHALL fail with an error naming both.

#### Scenario: Provider gone

- **Given** Dragon is assigned `old`, which does not exist, and the default is `openai`
- **When** Dragon's settings are read
- **Then** they are those of `openai`, ignoring the model chosen for `old`

### Requirement: Disabling does not stop existing use

The system SHALL refuse new assignments of a disabled provider, but an agent already assigned to it, or falling back to it as the default, SHALL keep getting its settings.

#### Scenario: Disable an assigned provider

- **Given** Wyvern is assigned `openai`
- **When** an admin disables `openai`
- **Then** Wyvern's settings still name `openai`, while assigning `openai` to another role is refused

### Requirement: Validating a provider with a live request

The system SHALL validate a provider with `POST /api/v1/providers/{name}/validate`, first checking that it is enabled and has a required key, then sending one short request to it. It answers 200 with `valid` and a readable `message`, and waits at most 30 seconds for the provider.

#### Scenario: Provider answers

- **Given** a correctly configured provider with default model `gpt-4o`
- **When** an admin validates it
- **Then** `valid` is true and the message is "Connected: the provider answered (model gpt-4o)."

#### Scenario: Required key missing

- **Given** an enabled provider that requires a key and has none
- **When** an admin validates it
- **Then** the reply is 200 with `valid` false, and nothing is sent to the provider

#### Scenario: Provider does not answer in time

- **Given** a provider that does not reply
- **When** 30 seconds pass
- **Then** `valid` is false and the message is "The provider did not answer within 30 s."

### Requirement: API keys encrypted at rest

The system SHALL store each provider API key only encrypted, under the current master key's id (`KoboldLair:ProviderConfig:MasterKeyId`, default `k1`) and tied to the provider's name regardless of case, so a stored value copied to another provider does not read.

#### Scenario: Stored form

- **Given** the default master key id
- **When** an admin sets a key for `openai`
- **Then** the stored value starts with `bfc1:k1:`

#### Scenario: Value copied between providers

- **Given** the stored value of `openai`'s key placed on provider `claude`
- **When** `claude`'s key is read
- **Then** decryption fails

### Requirement: Rotating the master key

At every start in database mode the system SHALL encrypt again, under the current master, each stored key held under a master in `KoboldLair:ProviderConfig:PreviousMasterKeys` or in the older format without a key id. A key that no configured master reads SHALL be logged as an error and left unchanged.

#### Scenario: New master

- **Given** keys stored under `k1`, `MasterKeyId` set to `k2`, and the old master listed under `PreviousMasterKeys` as `k1`
- **When** the server starts
- **Then** every key is stored under `k2`

#### Scenario: Old master not listed

- **Given** a key stored under `k1` and only `k2` configured
- **When** the server starts
- **Then** the start continues, an error names the provider, and its stored key is unchanged

### Requirement: Passphrase as a master key

The system SHALL accept a master key that is not base64 of at least 32 bytes as a passphrase, and warn about it in the log at startup.

#### Scenario: Short text as master

- **Given** the master key is the text `my secret`
- **When** the server starts
- **Then** it runs in database mode and logs a warning that the master key is a passphrase

### Requirement: Keys from the environment without a database

Without a master key the system SHALL take a required API key from the environment variable of the provider's type, else from `apiKey` in its configuration. The variables include `OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `GOOGLE_API_KEY`, `AZURE_OPENAI_API_KEY`, `GITHUB_COPILOT_TOKEN` and `ZAI_API_KEY`; an unlisted type uses its upper-case name followed by `_API_KEY`.

#### Scenario: Missing key

- **Given** an enabled `claude` provider that requires a key, with none configured
- **When** its configuration is checked
- **Then** the result is invalid with "API key required. Set environment variable: ANTHROPIC_API_KEY"

### Requirement: Only a required key is used

The system SHALL pass a stored or environment API key to the model service only for a provider marked as requiring one. A required key that is missing SHALL be logged as a warning when settings are read, without stopping the read.

#### Scenario: Key on a provider that needs none

- **Given** a `vllm` provider with `requiresApiKey` false and a stored key
- **When** an agent's settings for it are read
- **Then** they carry no API key

### Requirement: Assignments without a database

Without a master key the system SHALL load agent assignments from the user settings file at startup and write each change back to it as camelCase JSON. An unreadable file SHALL be logged and ignored, and a failed write SHALL be logged while the change stays in force until restart.

#### Scenario: Change survives a restart

- **Given** a server without a master key and a writable user settings file
- **When** Wyvern is assigned `claude` and the server restarts
- **Then** Wyvern still uses `claude`

#### Scenario: Broken file

- **Given** a user settings file that is not valid JSON
- **When** the server starts
- **Then** it logs a warning and every agent uses the default provider

### Requirement: Context window of the chosen model

The system SHALL include the chosen model's context window in an agent's provider settings when it is known and above 0, over a `contextWindow` set for the whole provider.

#### Scenario: Model with its own window

- **Given** a provider with `contextWindow` 32000 and model `big` stored with context window 200000
- **When** settings are read for an agent using `big`
- **Then** they carry a context window of 200000

### Requirement: Usage is recorded under the configured name

The system SHALL identify a provider to rate limiting and usage tracking by its configured name rather than its type or the service's own label, together with the agent type and, when given, the project.

#### Scenario: Two providers of one type

- **Given** providers `lan1` and `lan2`, both of type `vllm`
- **When** an agent on `lan2` calls its model with usage tracking on
- **Then** the call is tracked under `lan2`

### Requirement: Coding endpoint for Z.AI

The system SHALL ask for Z.AI's coding endpoint when a provider of type `zai`, `zhipu` or `zhipuai` serves a coding agent type and its configuration does not already set `useCodingEndpoint`. A base URL set on the provider is used instead of either Z.AI endpoint.

#### Scenario: Coding Kobold

- **Given** a `zai` provider with no base URL
- **When** a `csharp` Kobold is created on it
- **Then** its calls go to the coding endpoint

#### Scenario: Dragon

- **Given** the same provider
- **When** Dragon is created on it
- **Then** its calls go to the general endpoint

### Requirement: Provider commands on the web socket

The system SHALL answer `get_providers`, `get_providers_for_agent`, `configure_provider` and `validate_provider` on `/wyvern` in both modes, without checking `manage_config`. `validate_provider` checks only the configuration and sends nothing to the provider.

#### Scenario: Assign from the socket

- **Given** a connected caller and an enabled provider `claude` serving `all`
- **When** the caller sends `configure_provider` with agent type `dragon` and provider name `claude`
- **Then** the reply has `success: true` and Dragon is assigned `claude`

#### Scenario: Unknown provider

- **Given** no provider named `nope`
- **When** the caller sends `configure_provider` naming it
- **Then** the reply is an error saying the command failed unexpectedly, with an error reference

### Requirement: Provider settings from the chat

The system SHALL offer a `user_settings` tool to Dragon's Keeper, which shows the current assignments and the enabled providers, sets the provider of a role and sets or clears a Kobold type's override. Provider names are lower-cased before lookup.

#### Scenario: Clear a type's override

- **Given** an override for `python`
- **When** the tool runs `set_kobold_type` for `python` with provider `default`
- **Then** the override is removed

#### Scenario: Clear a role

- **Given** Dragon is assigned `claude`
- **When** the tool runs `set_provider` for `dragon` with provider `default`
- **Then** it replies "Error setting provider: Provider '' not found" and Dragon stays on `claude`
