---
id: TASK-130
parent: STORY-040
feature: null
status: done
priority: P2
assignee: ai
created: 2026-10-08
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Use the Birko config secret provider and field cipher; re-encrypt stored provider keys

## Context

`Security/ConfigSecretProvider.cs` (48) and `ProviderKeyCipher.cs` (55): key = SHA256(master), no key id, no associated data. Switching cipher changes the stored format.

Framework side: Birko TASK-532 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] Both local files deleted
- [x] A one-off migration re-encrypts existing provider keys into the versioned format; old values readable until migrated
- [x] Rotating the master secret is documented

## Out of scope

- The framework change itself (Birko TASK-532)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

Decided with the user 2026-12-03:
- **Masters.** Both forms are accepted, and the server warns on a passphrase:
  - a base64 master of 32 bytes or more is used as it is;
  - a passphrase is hashed with SHA-256, as before.
- **Key ids and previous keys.** `KoboldLair:ProviderConfig:MasterKeyId` (default `k1`) and `PreviousMasterKeys { id:
  master }`. Every stored key not under the current id is re-encrypted at startup. Rotation is documented in CLAUDE.md.
- **Binding.** Each key is bound to its provider's name as associated data.

## Notes

- **Done 2026-12-03.**
  - `Security/ProviderKeyProtection.cs` replaces `ProviderKeyCipher` and `ConfigSecretProvider`, both deleted. It reads
    the masters through Birko's `InMemorySecretProvider` (the `ISecretProvider` seam is kept for a Vault later) and
    encrypts with `FieldCipher`.
  - Associated data: `provider-api-key:<name, lower case>`.
  - A value with no envelope is read as TASK-073's format under each master's SHA-256.
  - The migration: `ProviderConfigurationService.MigrateStoredKeysAsync` runs at every start. It is idempotent, so the
    "one-off" migration is simply the first start; later starts carry out rotations.
  - The PATCH key endpoint encrypts under the stored provider name.
- **Tests.**
  - `ProviderKeyProtectionTests` (12):
    - the envelope and its key id;
    - the name binding, with case ignored;
    - null passes through;
    - base64 vs passphrase vs too-short base64;
    - a passphrase is stable;
    - the old format reads and migrates, under a passphrase or a base64 master and under a previous master;
    - rotation from k1 to k2, then k1 dropped;
    - a missing current or previous master names its id;
    - use before `InitializeAsync`.
  - `ProviderConfigurationServiceDbTests` (+3): an old-format row is re-encrypted at startup; a rotation re-encrypts
    every row; an unreadable row is left alone and startup goes on.
  - `ProvidersEndpointsTests` (+1): rotation through configuration on a real host, the key set through PATCH.
  - Mutations, 10, each killed:
    - no binding;
    - case-sensitive binding;
    - no legacy read;
    - legacy never migrates;
    - the passphrase never reported;
    - short base64 taken as a master;
    - no startup migration;
    - a migration failure throws;
    - Program ignoring `PreviousMasterKeys`;
    - Program ignoring `MasterKeyId`.
  - Full suite 1031/1031; the solution builds.
- **Human test.** A throwaway server (Testing, scratch database) with a passphrase master logs the warning and imports
  into its own database.
  - An earlier attempt left out `--no-launch-profile`, ran as Development and opened the real `koboldlair.db`.
  - It added six missing schema columns, the ones any current build adds on start. No provider key was rewritten: the
    two stored keys did not read under the scratch master and were left as they were.
