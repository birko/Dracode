---
id: TASK-251
parent: EPIC-016
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-04
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# The InMemory database provider starts without a connection string

## Context

Found 2026-12-04 while writing TASK-124's store telemetry test. `KoboldLair:Data:Provider = InMemory` can never start:

- `RepositoryFactory.StoreFactoryFor` requires `KoboldLair:Data:ConnectionString` for every backend except SQLite
  ("KoboldLair:Data:ConnectionString is required for the InMemory database.").
- Birko's `InMemoryStoreFactory` refuses any connection string ("Store backend 'InMemory' takes no connection string;
  leave it empty.").

CLAUDE.md's database section lists `InMemory` as a provider "for tests", but no configuration can reach it. Tests get
around it by calling `DataStores.Create("InMemory", "")` directly, so the configured path has never run.

## Acceptance criteria

- [x] `StoreFactoryFor` builds an InMemory factory from `Provider = InMemory` with no connection string
- [x] A connection string given for InMemory is refused with a message naming the setting, not Birko's error
- [x] Two `StoreFactoryFor` calls in one process share the InMemory factory, as the other backends' calls do
- [x] A test fails with the current code: `StoreFactoryFor(new DataStorageConfig { Provider = "InMemory" })` throws

## Out of scope

- Any change to Birko's InMemory factory

## Human test plan

N/A — covered by the test unless a criterion says otherwise.

## Implementation plan

`RepositoryFactory.StoreFactoryFor` handles InMemory before the connection-string rule. It passes Birko an empty
string, and refuses a configured one with DraCode's own message. The fix is DraCode's: Birko's InMemory factory takes
no connection string by design. No design question was open.

## Notes

- **Done 2026-12-05.**
  - The factory cache key is the backend in lower case plus the connection, so `InMemory` and `inmemory` share the one
    factory: the process is the in-memory database.
  - CLAUDE.md's database section says InMemory takes no connection string.
- **Tests.** `StoreFactoryTests` (+2):
  - `Provider = InMemory` with no connection string starts, is shared across calls (in any case), and a repository reads
    and writes through it (red before);
  - a connection string given for InMemory is refused, naming `KoboldLair:Data:ConnectionString` (red before).
  - Mutations, both killed: InMemory still demanding a connection string, a given one passed on to Birko.
  - Full suite 1053/1053; the solution builds.
- **Human test.** N/A, as planned.
