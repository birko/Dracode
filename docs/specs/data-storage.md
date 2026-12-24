---
area: data-storage
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair/Data/DataStores.cs
  - DraCode.KoboldLair/Data/Entities/ProjectEntity.cs
  - DraCode.KoboldLair/Data/Entities/TaskEntity.cs
  - DraCode.KoboldLair/Data/EntityMapper.cs
  - DraCode.KoboldLair/Data/Migrations/JsonToSqlMigration.cs
  - DraCode.KoboldLair/Data/Repositories/ITaskRepository.cs
  - DraCode.KoboldLair/Data/Repositories/Sql/SqlTaskRepository.cs
  - DraCode.KoboldLair/Data/RepositoryFactory.cs
  - DraCode.KoboldLair/Data/SqliteDatabaseSettings.cs
shaped-by: [FEATURE-019, FEATURE-026, FEATURE-029, FEATURE-031, FEATURE-032, FEATURE-033, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Data storage

## Purpose

This capability decides which database KoboldLair keeps its records in, opens it once for the whole server, and stores projects and tasks there. An operator chooses SQLite (the default), PostgreSQL or MongoDB in the settings; the registry, task scheduling, sign-in, usage tracking, runs and specification history all get their storage from it. It also moves the `projects.json` of an installation from before the database into it.

## Requirements

### Requirement: SQLite is the default database

The system SHALL store its records in a SQLite file when `KoboldLair:Data:Provider` is empty. The file is `KoboldLair:Data:SqLitePath`, default `koboldlair.db`, and a relative path is taken under the projects path.

#### Scenario: Nothing configured

- **Given** no `Provider` and no `ConnectionString`, and the projects path `./projects`
- **When** the server starts
- **Then** the records live in `./projects/koboldlair.db`

#### Scenario: Absolute path

- **Given** `SqLitePath` is an absolute path
- **When** the server starts
- **Then** that file is used as it is, whatever the projects path is

### Requirement: The database is chosen by name

The system SHALL accept `SqLite`, `PostgreSQL`, `MongoDB` and `InMemory` as `KoboldLair:Data:Provider`, in any letter case and ignoring spaces around the name, and SHALL refuse any other name.

#### Scenario: Lower-case name

- **Given** `Provider` is `postgresql` with a valid connection string
- **When** the server opens its storage
- **Then** PostgreSQL is used

#### Scenario: Unknown name

- **Given** `Provider` is `Oracle` and a connection string is set
- **When** the server opens its storage
- **Then** it fails with "Store backend 'Oracle' is not registered" and the list of registered backends

### Requirement: Server databases need a connection string

The system SHALL refuse PostgreSQL and MongoDB when `KoboldLair:Data:ConnectionString` is empty.

#### Scenario: PostgreSQL without a connection string

- **Given** `Provider` is `PostgreSQL` and `ConnectionString` is empty
- **When** the server opens its storage
- **Then** it fails with "KoboldLair:Data:ConnectionString is required for the PostgreSQL database."

### Requirement: A SQLite connection string wins over the file setting

The system SHALL use `KoboldLair:Data:ConnectionString` for SQLite when it is set, instead of `SqLitePath`. It takes a file path or `Data Source=…` with an optional password; a relative path is taken from the working directory, not from the projects path.

#### Scenario: Both set

- **Given** `ConnectionString` is `C:/data/kl.db` and `SqLitePath` is `koboldlair.db`
- **When** the server opens its storage
- **Then** the records live in `C:/data/kl.db`

#### Scenario: SQLite in-memory database

- **Given** `ConnectionString` is `:memory:` for SQLite
- **When** the server opens its storage
- **Then** it is refused, and the message points to the `InMemory` backend or a file path

### Requirement: The in-memory database takes no connection string

The system SHALL refuse a connection string for the `InMemory` provider. Its data belongs to the server process and is gone when the process ends.

#### Scenario: Connection string set

- **Given** `Provider` is `InMemory` and `ConnectionString` is `x`
- **When** the server opens its storage
- **Then** it fails with "KoboldLair:Data:ConnectionString must be empty for the InMemory database, which has nothing to connect to."

#### Scenario: Restart

- **Given** a project stored on `InMemory`
- **When** the server process is restarted
- **Then** the project is gone

### Requirement: The removed JSON backend is refused

The system SHALL refuse to start when `KoboldLair:Data:DefaultBackend` is set to anything but `SqLite` (any letter case), and the message names `KoboldLair:Data:Provider` as the setting to use.

#### Scenario: Old setting left in place

- **Given** `DefaultBackend` is `Json`
- **When** the server starts
- **Then** it stops with an error saying that the JSON backend was removed and every store needs a database

#### Scenario: Harmless leftover

- **Given** `DefaultBackend` is `sqlite`
- **When** the server starts
- **Then** the setting is accepted, and the database is still the one `Provider` names

### Requirement: One storage connection per database

The system SHALL share one store factory per provider and connection string across the whole process, so every capability reading or writing that database uses the same one.

#### Scenario: Two capabilities on one database

- **Given** `Provider` is `InMemory`
- **When** the project registry and the task store each open their storage
- **Then** both work on the same process-wide database

### Requirement: SQLite runs with a write-ahead log

The system SHALL ask SQLite to switch its database file to write-ahead logging (WAL) on first use, so recent commits may sit in `koboldlair.db-wal` beside the file.

#### Scenario: New database

- **Given** no database file, on a local disk
- **When** the first store opens it
- **Then** the file is in WAL mode

### Requirement: The SQLite folder is created

The system SHALL create the folder of the SQLite file when it is missing.

#### Scenario: Fresh installation

- **Given** the projects path does not exist
- **When** the server opens its storage for the first time
- **Then** the folder is created and the database file is made in it

### Requirement: Project and task tables are created on start

The system SHALL create the `projects`, `tasks` and `users` tables when their stores are opened and the tables are missing, on SQL databases.

#### Scenario: Empty PostgreSQL database

- **Given** an existing PostgreSQL database with no tables
- **When** the project, task and user stores are opened
- **Then** the three tables exist and are empty

### Requirement: Older task tables gain missing columns

The system SHALL add to an existing SQL `tasks` table each column it lacks when the task store is opened, logging each one. A failure is logged as an error and the start goes on.

#### Scenario: Table from an older version

- **Given** a `tasks` table without the `HandoffNote` column
- **When** the task store is opened
- **Then** the column is added and the existing tasks stay

#### Scenario: Column cannot be added

- **Given** the database refuses to alter the table
- **When** the task store is opened
- **Then** "Could not add missing tasks columns — task writes may fail" is logged and no error is raised

#### Scenario: MongoDB

- **Given** the configured database is MongoDB
- **When** the task store is opened
- **Then** no column repair is attempted

### Requirement: Declared indexes are added to existing tables

The system SHALL let a store declare indexes and create those missing on SQL databases and MongoDB, on a table that already exists too. An index that cannot be created is reported back rather than raised, and InMemory creates none.

#### Scenario: Existing table without the index

- **Given** a `pending_decisions` table made before its indexes were declared
- **When** the decision store is opened
- **Then** the missing indexes are created

#### Scenario: Index refused

- **Given** the database refuses one of the indexes
- **When** the decision store is opened
- **Then** the others are still created and the refused one is reported by name

### Requirement: Storage calls are traced and measured

The system SHALL record each read, count, create, update and delete of a store built on the shared repository as telemetry under the source and meter `Birko.Data.Store`, with its duration, and count failed operations separately.

#### Scenario: Failed write

- **Given** the database rejects a task write
- **When** the write is made
- **Then** the operation's trace has the status Error with the message, and the error count rises by one

### Requirement: Specification history lives in the configured database

The system SHALL keep specification events in the same database as the other records: in the `__Events` table on SQL databases, in MongoDB's own event store on MongoDB, and in memory on `InMemory`.

#### Scenario: PostgreSQL

- **Given** `Provider` is `PostgreSQL`
- **When** a specification change is recorded
- **Then** the event is a row in `__Events` of that database

### Requirement: History can be read across specifications

The system SHALL be able to read every stored event of one type, whichever specification it belongs to, with each event's owner id, version, data, id and time. This lets older history recorded under another id be found.

#### Scenario: Events under two ids

- **Given** two events of one type recorded under two different specification ids
- **When** the events of that type are scanned
- **Then** both are returned, each with its own specification id

### Requirement: A task is stored under its project and area

The system SHALL store a new task with the project id and area name it is added under, and return its task id. The task record takes that project id too.

#### Scenario: Read by area

- **Given** a task added to project `P1` in area `backend` and another in area `frontend`
- **When** the tasks of `P1` in `backend` are read
- **Then** only the first task is returned

### Requirement: Stored tasks keep their full state

The system SHALL store and return a task's text and full description, agent type, status, priority, dependencies, output files, error and its category, commit, commit failure, feature, specification version and hash, retry times, attempt counts and history, fix-task link, tried agent types, spend baseline, provider and handoff note.

#### Scenario: Restart

- **Given** a stored task with two dependencies, a commit and a handoff note on a file or server database
- **When** the server restarts and the task is read by id
- **Then** all of these values come back as they were written

### Requirement: A task update never loses its place

The system SHALL keep a stored task's area on an update, and its stored project id when the updated record carries none.

#### Scenario: Record loaded from a task file

- **Given** a stored task of project `P1`, area `backend`, and a changed record of it without a project id
- **When** the record is written
- **Then** the change is stored and the task still belongs to `P1`, `backend`

### Requirement: Updating an unknown task fails

The system SHALL refuse a full update of a task that is not stored, and SHALL do nothing when deleting, setting the status of, or setting or clearing the error of one.

#### Scenario: Full update

- **Given** no stored task `T9`
- **When** `T9` is updated
- **Then** it fails with "Task not found: T9" and no row is created

#### Scenario: Status change

- **Given** no stored task `T9`
- **When** its status is set to Done
- **Then** nothing happens and no error is raised

### Requirement: Setting an error marks the task failed

The system SHALL set a stored task's status to Failed whenever an error is set on it, together with the message and category.

#### Scenario: Transient failure

- **Given** a stored task that is Working
- **When** an error is set on it with a message and a category
- **Then** it reads Failed with that message and category

### Requirement: Clearing an error leaves the status

The system SHALL remove a stored task's error message, category and next retry time when its error is cleared, and SHALL leave its status and retry count as they are.

#### Scenario: Cleared before a retry

- **Given** a Failed task with an error, a next retry time and a retry count of 2
- **When** its error is cleared
- **Then** the message, category and next retry time are empty, the status is still Failed and the retry count is still 2

### Requirement: Task states and priorities are stored as fixed numbers

The system SHALL store a task's status as a number: Unassigned 0, NotInitialized 1, Working 2, Done 3, Failed 4, BlockedByFailure 5, AwaitingHumanDecision 6, Verify 7, Cancelled 8. Priority is stored as Low 0, Normal 1, High 2, Critical 3.

#### Scenario: Reading the table directly

- **Given** a task waiting on a person's review with priority High
- **When** its row in `tasks` is read
- **Then** its status is 7 and its priority is 2

### Requirement: Stored times read back as UTC

The system SHALL store project and task times as UTC moments and return them marked as UTC.

#### Scenario: Task creation time

- **Given** a task created at 10:00 UTC
- **When** it is read back on a server in another time zone
- **Then** its creation time is 10:00, marked UTC

### Requirement: Unreadable nested project data becomes the default

The system SHALL load a project or task even when one of its nested values, stored as JSON text, cannot be read, using that value's default. No error is reported.

#### Scenario: Damaged security settings

- **Given** a project row whose security settings are not valid JSON
- **When** the project is loaded
- **Then** it loads with sandbox mode `workspace` and no granted external paths

#### Scenario: Damaged dependency list

- **Given** a task row whose dependencies are not valid JSON
- **When** the task is read
- **Then** it has no dependencies and its other values are intact

### Requirement: Empty decision-gate overrides are not stored

The system SHALL store a project's decision-gate overrides only when at least one is set; a set of overrides with nothing in it is stored as none.

#### Scenario: Last override removed

- **Given** a project with one decision-gate override
- **When** that override is cleared and the project saved
- **Then** the project is stored with no overrides

### Requirement: A user's creation time is kept

The system SHALL keep the creation time of a stored user when the user's subject, display name or email is written again.

#### Scenario: Changed display name

- **Given** a stored user created last month
- **When** the same user is written with a new display name
- **Then** the new name is stored and the creation time is unchanged

### Requirement: A pre-database projects file is moved once

The system SHALL, at startup, move the projects and tasks of a `projects.json` in the projects path into the SQLite file named by `SqLitePath`, unless `<that file>.migrated` exists. It then writes that marker with the time and the counts. The original files stay.

#### Scenario: First start with the file

- **Given** a `projects.json` with 2 projects and no marker
- **When** the server starts
- **Then** both projects and their tasks are in `koboldlair.db` and `koboldlair.db.migrated` exists

#### Scenario: Later start

- **Given** the marker exists
- **When** the server starts
- **Then** `projects.json` is not read for a move again

### Requirement: The move continues past a failing item

The system SHALL carry on with the other projects and tasks when one cannot be moved, and log a warning for each failure. The marker is still written, so failed items are not tried again on the next start.

#### Scenario: One broken task file

- **Given** two areas, one with an unreadable task file
- **When** the move runs
- **Then** the other area's tasks are stored, a warning names the unreadable file, and the marker is written

#### Scenario: Broken projects file

- **Given** a `projects.json` that is not valid JSON
- **When** the move runs
- **Then** nothing is stored, a "Migration error" warning is logged and the marker is written with 0 projects and 0 tasks

### Requirement: The move makes project paths absolute

The system SHALL store the moved projects' specification, output, analysis and task file paths as absolute paths. Relative ones are resolved under the projects path, with any leading dots and slashes removed.

#### Scenario: Relative path

- **Given** a project whose specification path is `./my-app/specification.md`
- **When** it is moved
- **Then** its stored path is the full path of `my-app/specification.md` under the projects path

### Requirement: The move prefers a task area's JSON file

The system SHALL read each area's tasks from the `.json` file beside its markdown task file, from the markdown file when there is no JSON, and skip the area when neither exists.

#### Scenario: Markdown only

- **Given** an area with `backend-tasks.md` and no `backend-tasks.json`
- **When** the move runs
- **Then** the tasks are read from the markdown table and stored under that project and area

#### Scenario: No file

- **Given** an area whose task file no longer exists
- **When** the move runs
- **Then** the area is skipped without an error

### Requirement: The move replaces records already stored

The system SHALL, when a project or task being moved is already in the database under the same id, overwrite it with the values from the files instead of adding a second one.

#### Scenario: Marker deleted by hand

- **Given** projects already moved, `projects.json` still in place, and the marker removed
- **When** the server starts
- **Then** each project is still stored once, with the values from `projects.json`
