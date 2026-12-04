---
id: TASK-251
parent: EPIC-016
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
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

- [ ] `StoreFactoryFor` builds an InMemory factory from `Provider = InMemory` with no connection string
- [ ] A connection string given for InMemory is refused with a message naming the setting, not Birko's error
- [ ] Two `StoreFactoryFor` calls in one process share the InMemory factory, as the other backends' calls do
- [ ] A test fails with the current code: `StoreFactoryFor(new DataStorageConfig { Provider = "InMemory" })` throws

## Out of scope

- Any change to Birko's InMemory factory

## Human test plan

N/A — covered by the test unless a criterion says otherwise.

## Implementation plan

_Populated by `/tasks plan TASK-251` — leave empty until then._
