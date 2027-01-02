---
id: TASK-406
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-85, SH-86, SH-157, SH-158, SH-159, SH-160]
pr: null
github-issue: null
jira-key: null
---

# Upgrading from projects.json

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-85 (P3).** Projects imported from projects.json are invisible until the server is restarted.
  - Where: `DraCode.KoboldLair.Server/Program.cs:1017`
  - When: The first start of a server that finds an old projects.json: a one-time upgrade.
  - Needs: a pre-database projects.json not imported yet
  - Fix: Run the migration before anything resolves the repository, or hand it the registered repositories.
- **SH-86 (P3).** The projects.json import always writes to SQLite, even when another database is configured, and then marks itself done.
  - Where: `DraCode.KoboldLair.Server/Program.cs:1017`
  - When: The first start on PostgreSQL or MongoDB with an old projects.json in the projects folder.
  - Needs: KoboldLair:Data:Provider = PostgreSQL or MongoDB, and a projects.json
  - Fix: Build the migration's repositories from the configured store factory (the registered singletons).
- **SH-157 (P3).** The projects.json move always writes to the SQLite file, never to the configured database.
  - Where: `DraCode.KoboldLair/Data/Migrations/JsonToSqlMigration.cs:48`
  - When: First start with a pre-database projects.json on a server configured for PostgreSQL, MongoDB or a SQLite ConnectionString: its projects land in a file nothing reads. projects.json itself is left intact.
  - Needs: Data:Provider other than SqLite, or a Data:ConnectionString
  - Fix: Migrate through the server's own IProjectRepository and task repository.
- **SH-158 (P3).** Projects moved from projects.json are not visible until the next restart.
  - Where: `DraCode.KoboldLair.Server/Program.cs:1018`
  - When: The first start that moves a pre-database projects.json shows no projects until the server is restarted once more.
  - Needs: A pre-database projects.json (one-time upgrade)
  - Fix: Migrate through the server's own repository, or run the move before anything resolves it.
- **SH-159 (P3).** A failed projects.json move is still marked as done and never retried.
  - Where: `DraCode.KoboldLair.Server/Program.cs:1030`
  - When: projects.json does not parse, or one project's write fails, on the first start: those projects are never moved. The file is untouched, and deleting the marker retries the move.
  - Needs: A pre-database projects.json (one-time upgrade)
  - Fix: Write the marker only when result.Success; the move already updates projects that exist.
- **SH-160 (P3).** Moving a project resets its creation time to the time of the move.
  - Where: `DraCode.KoboldLair/Data/Migrations/JsonToSqlMigration.cs:126`
  - When: Any project moved from projects.json shows the day of the upgrade as its creation date.
  - Needs: A pre-database projects.json (one-time upgrade)
  - Fix: Keep a CreatedAt already set when adding a migrated project.

## Acceptance criteria

- [x] SH-85 no longer happens
- [x] SH-86 no longer happens
- [x] SH-157 no longer happens
- [x] SH-158 no longer happens
- [x] SH-159 no longer happens
- [x] SH-160 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

1. SH-85, SH-86, SH-157, SH-158: the move uses the server's registered repositories, so it writes to the configured database and the projects show at once.
2. SH-159: the marker is written only when everything was moved. The next start tries the rest: what the database holds stays as it is (the old move overwrote it, which a repeated try must not), and a project deleted meanwhile is not brought back (`.migrated.partial` keeps the ids).
3. SH-160: a project added with a creation time keeps it.

A server that upgraded on another database before this has the marker and its projects in the wrong file: delete the marker and restart.
