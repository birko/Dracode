---
area: project-registry
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Services/CommandHandlers/ProjectConfigCommandHandler.cs
  - DraCode.KoboldLair/Agents/Tools/AddExistingProjectTool.cs
  - DraCode.KoboldLair/Agents/Tools/AgentConfigurationTool.cs
  - DraCode.KoboldLair/Agents/Tools/CancelProjectTool.cs
  - DraCode.KoboldLair/Agents/Tools/DeleteProjectTool.cs
  - DraCode.KoboldLair/Agents/Tools/PauseProjectTool.cs
  - DraCode.KoboldLair/Agents/Tools/ProjectApprovalTool.cs
  - DraCode.KoboldLair/Agents/Tools/ResetProjectTool.cs
  - DraCode.KoboldLair/Agents/Tools/ResumeProjectTool.cs
  - DraCode.KoboldLair/Agents/Tools/SuspendProjectTool.cs
  - DraCode.KoboldLair/Data/Repositories/IProjectRepository.cs
  - DraCode.KoboldLair/Data/Repositories/Sql/SqlProjectRepository.cs
  - DraCode.KoboldLair/Models/Configuration/AgentConfig.cs
  - DraCode.KoboldLair/Models/Configuration/AgentsConfig.cs
  - DraCode.KoboldLair/Models/Projects/Project.cs
  - DraCode.KoboldLair/Models/Projects/ProjectExecutionState.cs
  - DraCode.KoboldLair/Models/Projects/ProjectInfo.cs
  - DraCode.KoboldLair/Models/Projects/ProjectPaths.cs
  - DraCode.KoboldLair/Models/Projects/ProjectStatistics.cs
  - DraCode.KoboldLair/Models/Projects/ProjectStatus.cs
  - DraCode.KoboldLair/Models/Projects/ProjectTimestamps.cs
  - DraCode.KoboldLair/Models/Projects/ProjectTracking.cs
  - DraCode.KoboldLair/Models/Projects/ProjectWorkspace.cs
  - DraCode.KoboldLair/Services/ProjectReferenceDiscoverer.cs
  - DraCode.KoboldLair/Services/ProjectRepository.cs
  - DraCode.KoboldLair/Services/ProjectService.cs
  - DraCode.KoboldLair/Validation/ProjectConfigValidator.cs
shaped-by: [FEATURE-003, FEATURE-017, FEATURE-018, FEATURE-019, FEATURE-026, FEATURE-029, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Project registry

## Purpose

The registry holds every project KoboldLair knows: its owner, status, execution state, file locations, agent settings, access rules and import details. It creates and imports projects, approves them for processing, pauses, cancels, resets and deletes them. Dragon's council tools, the web client, the REST API and every background service of the pipeline read it to decide which projects to work on and how.

## Requirements

### Requirement: Project records survive a restart

The system SHALL store each project as a record in the configured database, load all records at startup, and answer reads from memory while writing every change to the database.

#### Scenario: Restart after a change

- **Given** a project whose execution state was set to `Paused`
- **When** the server restarts
- **Then** the project is listed again with the same id, owner, status, paths, agent settings and state `Paused`

#### Scenario: Update of an unknown project

- **Given** no stored project with the given id
- **When** an update for that id is written
- **Then** it fails with "Project not found: <id>" and nothing is created

### Requirement: Older databases gain missing columns

The system SHALL add, at startup, any column an existing SQL projects table lacks. A failure to add one is logged as an error and does not stop the start.

#### Scenario: Table from an older version

- **Given** a projects table created before the lifecycle switch existed
- **When** the server starts
- **Then** the missing column is added and the projects load

### Requirement: Creation and update times

The system SHALL stamp a project's created and updated times with the current UTC time when it is added, and its updated time on every later write.

#### Scenario: Settings change

- **Given** a stored project
- **When** its Kobold limit is changed
- **Then** its updated time moves to the time of the change and its created time stays

### Requirement: An owner is required

The system SHALL refuse to register or import a project without an owner id.

#### Scenario: Blank owner

- **Given** a caller with no subject
- **When** a project is registered with an empty owner
- **Then** the registration fails with an argument error and no record is added

### Requirement: Starting state of a new project

The system SHALL register a new project with status `Prototype`, execution state `Running`, and the Wyrm, Wyvern, Drake, Kobold Planner and Kobold agents enabled, each with a parallel limit of 1, no timeout and no provider override. The lifecycle layer is on unless the caller says otherwise, and commits of its files are on.

#### Scenario: New specification

- **Given** no project for a specification
- **When** the specification is registered under the name "Todo App"
- **Then** the project is `Prototype` and `Running`, and all five agents are enabled

#### Scenario: Lifecycle layer declined

- **Given** the person said no to the lifecycle layer
- **When** the project is registered
- **Then** the layer is off for that project

### Requirement: Registering twice returns the existing project

The system SHALL return the existing project, unchanged, when a specification is registered whose path, or whose project name, already belongs to a project. The comparison takes no account of the owner.

#### Scenario: Same name

- **Given** a project named "Todo App"
- **When** another specification is registered under "todo app"
- **Then** the existing project is returned and no second record is created

### Requirement: Project folder

The system SHALL create a project's folder under the projects path (default `./projects`), named after the project: characters invalid in file names act as separators replaced by `_`, spaces become `-`, and letters are lower case. When git is installed the folder is initialised as a git repository; a git failure is only logged.

#### Scenario: Name with spaces

- **Given** the default projects path
- **When** a folder is created for "My Todo App"
- **Then** `./projects/my-todo-app` exists and, with git installed, is a repository

#### Scenario: Git is missing

- **Given** a machine without git
- **When** the folder is created
- **Then** the folder exists and creation succeeds without a repository

### Requirement: Lookup by name

The system SHALL find a project by name ignoring letter case, and otherwise by comparing the folder form of both names, so a folder name finds its project.

#### Scenario: Folder name used

- **Given** a project named "My Todo App"
- **When** it is looked up as `my-todo-app`
- **Then** that project is found

### Requirement: Fuzzy lookup

The system SHALL offer a looser name search that, when no name matches, accepts a project whose name contains the search text or is contained in it, then one whose folder name does. Texts under 3 characters take no part in the partial match.

#### Scenario: Longer name given

- **Given** a project "birko.framework"
- **When** the search text is "birko.framework-master-specification"
- **Then** "birko.framework" is found

#### Scenario: Short text

- **Given** a project "birko.framework"
- **When** the search text is "bi"
- **Then** no project is found

### Requirement: Lookup by specification path

The system SHALL match a specification path by its full path, ignoring letter case and treating a backslash as a separator on every operating system.

#### Scenario: Mixed separators

- **Given** a project stored with the path `./projects/app\specification.md`
- **When** it is looked up as `./projects/app/specification.md`
- **Then** the project is found

### Requirement: Scan of an existing directory

The system SHALL, on `add_existing_project` with action `scan`, report a directory's file, folder and size totals, its 8 most frequent technologies, detected project kinds, its first 8 folders and 6 files, and up to 20 project references, without registering anything. Dependency and build folders such as `node_modules`, `.git`, `bin` and `dist` are left out of the totals, as are folders more than 10 levels down.

#### Scenario: Scan before import

- **Given** a folder with a solution file and a `node_modules` folder
- **When** it is scanned
- **Then** the reply names ".NET Solution", does not count files in `node_modules`, and invites the `register` action

#### Scenario: Missing directory

- **Given** a path that does not exist
- **When** it is scanned or registered
- **Then** the reply is "Error: Directory does not exist: <path>"

### Requirement: Import of an existing codebase

The system SHALL, on `add_existing_project` with action `register`, create a `Prototype` project that points at the source directory, with its own KoboldLair folder and no specification yet. The lifecycle layer and commits of its files are off. The name defaults to the directory's name.

#### Scenario: Import

- **Given** an existing directory `C:\Source\Shop`
- **When** it is registered without a name
- **Then** a project "Shop" is created with the source path recorded and the reply asks for a specification

#### Scenario: Already imported

- **Given** a project imported from the same source path, or one with the same name
- **When** the directory is registered again
- **Then** the existing project's id is returned and no record is added

### Requirement: Agents of an imported project start disabled

The system SHALL leave all pipeline agents of an imported project disabled at import; they are enabled by a person's change or by the initialisation at the next server start.

#### Scenario: Fresh import

- **Given** a server that is running
- **When** a codebase is imported
- **Then** its Wyrm, Wyvern, Drake, Kobold Planner and Kobold agents read as disabled

### Requirement: External directories granted at import

The system SHALL, at import, add the source directory and every directory of a referenced project outside it to the project's allowed external paths, and record the external references with name, path and relative path. The sandbox mode stays `workspace` until a later grant or the next start. A discovery failure is logged and the import stands.

#### Scenario: Sibling project referenced

- **Given** a solution in `C:\Source\Shop` that references `C:\Source\Common\Common.csproj`
- **When** `C:\Source\Shop` is imported
- **Then** `C:\Source\Shop` and `C:\Source\Common` are both allowed external paths

### Requirement: Which project file is read for references

The system SHALL read references from the first project file found in the directory's root, in this order: `.sln`, `.slnx`, `.code-workspace`, `package.json` with workspaces, `go.work`, `Cargo.toml` with a workspace, `pom.xml` with modules, `tsconfig.json` with references, `.csproj`, `.fsproj`. For a solution it also follows the project references of each listed C# or F# project.

#### Scenario: Solution and package file together

- **Given** a root with both `Shop.sln` and a `package.json` with workspaces
- **When** references are discovered
- **Then** they come from `Shop.sln` and the project type is `dotnet`

#### Scenario: Unreadable project file

- **Given** a `.slnx` file that is not valid XML
- **When** references are discovered
- **Then** no references are returned and no error is raised

### Requirement: Approval opens a project for processing

The system SHALL move a project from `Prototype` to `New` only when `approve_specification` is called with a confirmation of `yes`, `confirmed`, `approved`, `correct` or `looks good`.

#### Scenario: Approved

- **Given** a `Prototype` project with a specification
- **When** it is approved with confirmation `yes`
- **Then** its status is `New`

#### Scenario: Not in Prototype

- **Given** a project with status `Analyzed`
- **When** it is approved
- **Then** the reply is an error saying the project must exist and be in 'Prototype' status, and nothing changes

#### Scenario: Unclear confirmation

- **Given** a `Prototype` project
- **When** the confirmation is `maybe`
- **Then** the tool refuses with "Invalid confirmation" and the status stays

### Requirement: Approval needs a specification file

The system SHALL, when an approved project has no specification path, take `specification.md` from its folder, and refuse the approval when that file does not exist.

#### Scenario: Import without a specification

- **Given** an imported project with no `specification.md` in its KoboldLair folder
- **When** it is approved
- **Then** the approval is refused and the status stays `Prototype`

### Requirement: Approval is committed and recorded

The system SHALL, on approval, commit all files of the project's folder with the message "Initial commit: <name> specification" when it is a git repository, and record who approved in the specification's history. A failure of either is logged and the approval stands.

#### Scenario: Git commit fails

- **Given** a `Prototype` project whose commit cannot be made
- **When** it is approved
- **Then** the project is `New` and only a warning is logged

### Requirement: Changed specification triggers reprocessing

The system SHALL set a project to `SpecificationModified` when its specification changes while its status is `Analyzed`, `InProgress` or `Completed`; an `InProgress` project's Drakes are stopped first. In any other status the change leaves the status as it is.

#### Scenario: Change during work

- **Given** an `InProgress` project
- **When** its specification is edited
- **Then** its Drakes stop and its status becomes `SpecificationModified`

#### Scenario: Change during verification

- **Given** a project with status `AwaitingVerification`
- **When** its specification is edited
- **Then** the status stays `AwaitingVerification`

### Requirement: Status after an analysis

The system SHALL set a project to `Analyzed` only when every area of the analysis has its tasks and the Wyrm agent is enabled. Otherwise it stays `WyrmAssigned` and the unfinished areas are kept for the next cycle. An analysis that fails sets `Failed` with "Analysis failed: <reason>".

#### Scenario: One area failed

- **Given** an analysis with areas backend and frontend, where frontend's tasks could not be created
- **When** the analysis ends
- **Then** the project is `WyrmAssigned` with frontend pending

#### Scenario: Wyrm disabled

- **Given** a project whose Wyrm agent is disabled
- **When** its analysis creates tasks for every area
- **Then** the project stays `WyrmAssigned`

### Requirement: Retry of a failed analysis

The system SHALL let a `Failed` project, and only such a project, be sent back to `New`: its agents are released and its error message and pending areas are cleared.

#### Scenario: Failed project

- **Given** a project with status `Failed`
- **When** its analysis is retried
- **Then** its status is `New` with no error message

#### Scenario: Healthy project

- **Given** a project with status `InProgress`
- **When** a retry is asked for
- **Then** it is refused and nothing changes

### Requirement: Fresh analysis after an overturned answer

The system SHALL, when a person overturns an agent's answer to a project-wide question, delete the project's task files and task records, clear its analysis time and return it to `WyrmAssigned`, but only while every task is still unassigned. Otherwise nothing changes and the number of started tasks is returned.

#### Scenario: Work has begun

- **Given** a project with 5 tasks, 2 of them not unassigned
- **When** the answer is overturned
- **Then** the result is 2 and the tasks stay

### Requirement: Execution state

The system SHALL let a project be moved between `Running`, `Paused` and `Suspended` independently of its status, through `pause_project`, `suspend_project` and `resume_project`. A `Completed` or `Failed` project cannot be paused or suspended.

#### Scenario: Pause and resume

- **Given** a `Running` project with status `InProgress`
- **When** it is paused and then resumed
- **Then** its state is `Paused`, then `Running`, and its status stays `InProgress`

#### Scenario: Completed project

- **Given** a project with status `Completed`
- **When** `pause_project` is called
- **Then** the reply is "Error: Could not pause project" and the state stays

### Requirement: Cancellation is final

The system SHALL cancel a project only on a confirmation of `yes` or `confirmed`, keep its files, and refuse every later change to another execution state.

#### Scenario: Resume after cancel

- **Given** a `Cancelled` project
- **When** `resume_project` is called
- **Then** it is refused and the project stays `Cancelled`

#### Scenario: No confirmation

- **Given** a running project
- **When** `cancel_project` is called without `confirmation`
- **Then** the reply asks for the user's confirmation and nothing changes

### Requirement: Only a cancelled project can be deleted

The system SHALL refuse to delete a project whose execution state is not `Cancelled`. `delete_project` also requires `confirm` set to `confirmed`.

#### Scenario: Paused project

- **Given** a project in state `Paused`
- **When** `delete_project` is called with `confirmed`
- **Then** the reply says only a cancelled project can be deleted and to use `cancel_project` first

### Requirement: What a deletion removes

The system SHALL, on deletion, unpublish the project's preview, stop its Drakes and Wyvern, remove its decisions, tasks and plans, and delete its record. A preview, decision or folder that cannot be removed does not stop the deletion; the reply names it.

#### Scenario: Locked folder

- **Given** a cancelled project whose folder holds a file in use
- **When** it is deleted with its files
- **Then** the record is gone and the reply says the folder could not be deleted and must be removed by hand

### Requirement: Which files a deletion touches

The system SHALL delete files only when asked (`delete_files`, off by default in the tool), and only the project's own folder inside the projects path. An imported project's source directory is never deleted.

#### Scenario: Imported project

- **Given** a cancelled project imported from `C:\Source\Shop`
- **When** it is deleted with `delete_files` true
- **Then** its folder under the projects path is removed and `C:\Source\Shop` is untouched

### Requirement: Reset to reprocess from the specification

The system SHALL, on `reset_project` with `confirm` set to `yes`, stop the project's agents, clear its analysis, error and verification data, and set it to `New` and `Running`. `Cancelled` projects are refused.

#### Scenario: Reset

- **Given** a `Failed`, `Paused` project with an analysis
- **When** it is reset
- **Then** it is `New` and `Running`, and Wyrm takes it up on its next cycle

#### Scenario: Cancelled project

- **Given** a `Cancelled` project
- **When** it is reset
- **Then** the reply says to delete and recreate it instead

### Requirement: What a reset deletes

The system SHALL, on a reset, delete from the project's git root `wyrm-recommendation.json`, `analysis.md`, `analysis.json`, `tasks/`, `kobold-plans/`, `planning-context.json`, `notifications.json`, `specification.features.json`, `workspace/` and `.worktrees/`, plus `dragon-history.json` unless `keep_history` is true. `specification.md` and Wyrm's lasting records stay. For an imported project the git root is its source directory.

#### Scenario: Features and specification

- **Given** a KoboldLair-created project with a specification and three features
- **When** it is reset
- **Then** `specification.md` is still there and the features file is gone

#### Scenario: Imported project

- **Given** an imported project whose source directory has a `tasks` folder
- **When** it is reset
- **Then** that `tasks` folder in the source directory is deleted

### Requirement: Enabling and disabling agents

The system SHALL let the Wyvern, Wyrm, Drake and Kobold agents of a project be switched on or off, by name or id through `manage_agents` and by id through the `toggle_agent` command.

#### Scenario: Disable Drake

- **Given** a project "shop" with Drake enabled
- **When** `manage_agents` is called with action `disable` and agent type `drake`
- **Then** the reply confirms it and `get` shows Drake as disabled

#### Scenario: Unknown agent type

- **Given** a project "shop"
- **When** `manage_agents` is called with agent type `dragon`
- **Then** the reply is an error listing wyvern, wyrm, drake and kobold

### Requirement: Parallel limits

The system SHALL keep a parallel limit per agent type and project, 1 by default, and refuse a limit below 1 set through `manage_agents` or `update_project_config`.

#### Scenario: Raise the Kobold limit

- **Given** a project with the default limits
- **When** `update_project_config` sends `maxParallelKobolds` 4
- **Then** `get_project_config` returns 4

#### Scenario: Zero

- **Given** any project
- **When** `manage_agents` `set_limit` is called with limit 0
- **Then** the reply is "Error: 'limit' must be at least 1."

### Requirement: Provider and model per agent

The system SHALL let each agent of a project carry its own provider and model. No provider means the global default. Setting a provider replaces the model too, so a provider set without a model clears the model.

#### Scenario: Override without a model

- **Given** a project whose Wyvern uses provider `openai` with model `gpt-4o`
- **When** `update_project_providers` sets Wyvern's provider to `claude` with no model
- **Then** `get_project_providers` shows `claude` and no model

### Requirement: Full configuration replace

The system SHALL replace a project's whole agent settings, security settings, or both, with what `update_project_config_full` sends; a part not sent stays. An agent left out of the sent agent settings falls back to disabled with a limit of 1. Values are stored without checking limits, modes or paths.

#### Scenario: Only Kobold sent

- **Given** a project with all agents enabled
- **When** `update_project_config_full` sends `agents` holding only an enabled `kobold`
- **Then** Kobold is enabled and the other four agents are disabled

### Requirement: Configuration reset

The system SHALL, on `delete_project_config`, enable all five agents with a limit of 1, except Kobold with 4, clear their providers, models and timeouts, set the sandbox mode to `workspace` and drop every allowed external path.

#### Scenario: Reset settings

- **Given** a project with two allowed external paths and a Kobold provider override
- **When** `delete_project_config` is sent
- **Then** it has no external paths, no override, and a Kobold limit of 4

### Requirement: Configuration commands take any project id

The system SHALL answer the project configuration commands on `/wyvern` for whichever project id they name, without comparing its owner to the caller. `get_all_project_configs` returns every project with the server's default limits.

#### Scenario: Another person's project

- **Given** a caller who does not own project P
- **When** the caller sends `get_project_config_full` for P
- **Then** P's agent and security settings are returned

#### Scenario: Unknown project

- **Given** no project with id `x`
- **When** `get_project_config` is sent for `x`
- **Then** the reply is the error "Project not found"

### Requirement: Default agent settings at startup

The system SHALL, at every start, enable all agents of a project whose Wyrm, Wyvern and Drake are all disabled and whose Wyvern has no provider. It also stores the current global Wyvern provider for Wyvern and Drake, and the global Kobold provider for Kobold.

#### Scenario: Imported project after a restart

- **Given** an imported project whose agents are all disabled
- **When** the server restarts
- **Then** all five agents are enabled and Wyvern, Drake and Kobold name the global providers

### Requirement: Granting an external path

The system SHALL accept as an external path only an absolute path that is not a drive or file system root, store it resolved and without a trailing separator, and keep it once. A grant to a project in sandbox mode `workspace` moves it to `relaxed`.

#### Scenario: Grant

- **Given** a project in mode `workspace`
- **When** `C:\libs\..\shared\` is granted
- **Then** `C:\shared` is stored and the mode is `relaxed`

#### Scenario: Drive root

- **Given** any project
- **When** `C:\` is granted
- **Then** it is refused with a message asking for a folder inside it

### Requirement: Withdrawing an external path

The system SHALL remove an allowed external path that matches the given one, ignoring letter case, and report when none matched. The sandbox mode does not change back.

#### Scenario: Not granted before

- **Given** a project without `C:\other`
- **When** `C:\other` is withdrawn
- **Then** the result says nothing was removed

### Requirement: Existing grants keep working at startup

The system SHALL, at startup, move every project that is in sandbox mode `workspace` and has allowed external paths to `relaxed`.

#### Scenario: Older project

- **Given** a stored project in mode `workspace` with one external path
- **When** the server starts
- **Then** its mode is `relaxed`

### Requirement: Where a project's code is

The system SHALL treat an imported project's source directory as its code folder while that directory exists, and otherwise the `workspace` folder inside the project's own folder.

#### Scenario: Source directory gone

- **Given** an imported project whose source directory was moved away
- **When** its code folder is asked for
- **Then** it is `workspace` in the project's KoboldLair folder

### Requirement: Project statistics

The system SHALL count projects in total and for the statuses `Prototype`, `New`, `WyrmAssigned`, `Analyzed`, `SpecificationModified`, `InProgress`, `Completed` and `Failed`. Projects in `AwaitingVerification` or `Verified` count only in the total.

#### Scenario: One project being verified

- **Given** two projects, one `New` and one `AwaitingVerification`
- **When** the statistics are read
- **Then** the total is 2, new is 1 and every other count is 0
