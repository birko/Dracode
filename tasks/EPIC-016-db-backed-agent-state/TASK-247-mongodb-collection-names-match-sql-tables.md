---
id: TASK-247
parent: EPIC-016
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-02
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

# MongoDB collection names match the SQL table names

## Context

Found 2026-12-02 during Birko TASK-1024's human test (an API key issued on a scratch MongoDB database). The OAuth
client landed in `oauth_clients`, but DraCode's key-owner record landed in a collection named `ServiceKeyEntity`: the
entity's `[Table("service_keys")]` is read by the SQL stores and not by the MongoDB store, which names the collection
after the class. Every DraCode entity is probably named the same way on MongoDB, so one database reads differently
from the others, and a rename later means moving data.

The framework session (2026-12-02) suggested putting `[Table("service_keys")]` on the entity, but it already carries
that attribute and MongoDB still named the collection `ServiceKeyEntity`, so the MongoDB store reads some other name
source. It also warned that a rename leaves data under the old collection unread unless it is moved.

**Answered (framework session, 2026-12-02): by design, the fix is DraCode's.** The entities use Birko's SQL attribute
(`Birko.Data.SQL.Attributes.Table`). The MongoDB, Cosmos and Elasticsearch stores read only the .NET
`System.ComponentModel.DataAnnotations.Schema.Table`, through `StorageName.Of` (Birko.Data.Core). The SQL stores read
the .NET attribute too, so moving every entity to it keeps the SQL names and gives MongoDB the same ones. No Birko
change is needed.

## Acceptance criteria

- [x] Find out how Birko's MongoDB store names a collection: from the .NET `[Table]` only (see above)
- [x] Every DraCode entity on Birko's SQL `[Table]` moves to the .NET `[System.ComponentModel.DataAnnotations.Schema.Table]`, same name
- [x] Every DraCode entity's MongoDB collection has the same name as its SQL table
- [x] A test fails when an entity's MongoDB collection name differs from its table name
- [x] CLAUDE.md's database section says what a MongoDB database's collections are called

## Out of scope

- Moving data in an existing MongoDB database (none is in use yet)

## Human test plan

- [x] On a scratch MongoDB database, issue an API key and create a project: `db.getCollectionNames()` shows `service_keys` and `projects`

## Implementation plan

The answer recorded above held: every entity moves to .NET's `[Table]`, with the same name. Birko's SQL loader
(`DataBase_Table.ComputeTable`) reads both attributes, so every SQL table keeps its name and an existing database is
read as it is. `StorageName.Of` (MongoDB, Cosmos, Elasticsearch) reads only .NET's. No design question was open.

## Notes

- **Done 2026-12-05.**
  - All 13 entities in `DraCode.KoboldLair/Data/Entities` carry `[Schema.Table("…")]`, through
    `using Schema = System.ComponentModel.DataAnnotations.Schema;`. The alias is needed because they still use Birko's
    `[MaxLengthField]`, `[RequiredField]` and `[IndexedField]`, and a bare `[Table]` would be ambiguous with Birko's
    `Table`.
  - CLAUDE.md's MongoDB line says a collection has its SQL table's name.
- **Tests.** `StoredNamesTests` (5), red before:
  - every entity's `StorageName.Of` equals its SQL table name;
  - no entity carries Birko's SQL `[Table]`;
  - `service_keys`, `projects` and `tasks` keep their names on both sides.
- **Found on the way.** `WyvernCommandTests`' log capture enumerated its list without the lock it adds under. That's
  mine from TASK-137, and it failed once under full-suite load, when background services logged mid-assertion. It now
  reads a snapshot taken under the lock.
- **Full suite** 1058/1058; the solution builds.
- **Human test.** Run on a throwaway MongoDB container (port 27117, removed afterwards).
  - A project and a service key were written through `SqlProjectRepository` and `ServiceKeyRegistry` on a factory for
    `mongodb://localhost:27117/kl247`. `db.getCollectionNames()` showed `projects` and `service_keys`.
  - Planned through REST on a throwaway server instead, but a hand-signed token was refused ("signature key was not
    found"), so the same repositories the server uses wrote the records.
