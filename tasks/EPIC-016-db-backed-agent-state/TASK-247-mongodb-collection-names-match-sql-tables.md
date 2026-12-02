---
id: TASK-247
parent: EPIC-016
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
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
- [ ] Every DraCode entity on Birko's SQL `[Table]` moves to the .NET `[System.ComponentModel.DataAnnotations.Schema.Table]`, same name
- [ ] Every DraCode entity's MongoDB collection has the same name as its SQL table
- [ ] A test fails when an entity's MongoDB collection name differs from its table name
- [ ] CLAUDE.md's database section says what a MongoDB database's collections are called

## Out of scope

- Moving data in an existing MongoDB database (none is in use yet)

## Human test plan

- [ ] On a scratch MongoDB database, issue an API key and create a project: `db.getCollectionNames()` shows `service_keys` and `projects`

## Implementation plan

_Populated by `/tasks plan TASK-247` — leave empty until then._
