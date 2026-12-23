---
area: workspace-security
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair/Agents/Tools/ExternalPathTool.cs
  - DraCode.KoboldLair/Models/Configuration/SandboxModes.cs
  - DraCode.KoboldLair/Models/Configuration/SecurityConfig.cs
  - DraCode.KoboldLair/Services/CommandEnvironment.cs
  - DraCode.KoboldLair/Services/ProjectCommandSandbox.cs
shaped-by: []
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Workspace Security

## Purpose

Workspace security decides what a project's agents may reach on the server: which folders outside the project they may read and write, whether their commands may use the network, and which environment those commands start with. The person grants and revokes external paths through Dragon's Keeper; Kobolds, the planner and the verification steps run under the result, and operators choose whether commands may run where no real boundary is available.

## Requirements

### Requirement: Three sandbox modes

The system SHALL read a project's stored sandbox mode as one of `workspace`, `relaxed` or `strict`, ignoring letter case and surrounding spaces, and SHALL treat a missing or unknown value as `workspace`.

#### Scenario: Unknown stored value

- **Given** a project whose stored sandbox mode is `open`
- **When** `GET /api/v1/projects/{id}` is read
- **Then** its `sandboxMode` is `workspace`

#### Scenario: Different spelling

- **Given** a project whose stored sandbox mode is ` Strict `
- **When** its mode is evaluated
- **Then** it counts as `strict`

### Requirement: Default security settings

The system SHALL give a new project the sandbox mode `workspace` and an empty list of allowed external paths.

#### Scenario: New project

- **Given** a project just created, not imported
- **When** its security settings are read
- **Then** the mode is `workspace` and no external path is allowed

### Requirement: External paths open only in relaxed mode

The system SHALL give a project's Kobolds, their planner and their commands the granted external paths only while the project's mode is `relaxed`.

#### Scenario: Relaxed project

- **Given** a project in `relaxed` mode with `/srv/shared` granted
- **When** a Kobold is summoned for one of its tasks
- **Then** its file tools accept paths under `/srv/shared`

#### Scenario: Strict project

- **Given** a project in `strict` mode with `/srv/shared` in its list
- **When** a Kobold is summoned for one of its tasks
- **Then** the Kobold gets no external paths

### Requirement: Listing allowed paths

The system SHALL list a project's allowed external paths as a numbered table when `manage_external_paths` is called with action `list`, and SHALL say that none are allowed when the list is empty.

#### Scenario: Two paths granted

- **Given** a project with two allowed paths
- **When** the tool runs `list` for it
- **Then** the reply is a table with rows 1 and 2, one path in each

#### Scenario: Nothing granted

- **Given** a project with no allowed paths
- **When** the tool runs `list` for it
- **Then** the reply says no external paths are allowed and that `add` grants access

### Requirement: Project is named by id or name

The system SHALL accept a project's id or its name, ignoring letter case, in `manage_external_paths`, matching it among the projects visible to the session, and SHALL use a value that matches none of them as a project id as given.

#### Scenario: By name

- **Given** a visible project named `Todo App`
- **When** the tool is called with project `todo app`
- **Then** it acts on that project

#### Scenario: Add for an unknown project

- **Given** no project has the name or id `nope`
- **When** the tool runs `add` for `nope` with a folder that exists
- **Then** the reply is an error saying `Project not found: nope`

#### Scenario: List for an unknown project

- **Given** no project has the name or id `nope`
- **When** the tool runs `list` for `nope`
- **Then** the reply says no external paths are allowed for `nope`, not that the project is missing

### Requirement: Required tool arguments

The system SHALL refuse a `manage_external_paths` call without a `project`, an `add` or `remove` without a `path`, and any action other than `list`, `add` or `remove`, changing nothing.

#### Scenario: Missing project

- **Given** a call with action `list` and no project
- **When** the tool runs
- **Then** the reply is `Error: 'project' parameter is required.`

#### Scenario: Missing path

- **Given** a call with action `add`, a project and no path
- **When** the tool runs
- **Then** the reply is an error saying `path` is required for `add`

#### Scenario: Unknown action

- **Given** a call with action `clear` and a project
- **When** the tool runs
- **Then** the reply is `Unknown action. Use 'list', 'add', or 'remove'.`

### Requirement: Granting an external path

The system SHALL add an existing file or folder to the project's allowed external paths on `add`, storing its resolved full path without a trailing separator, and SHALL reply with the granted path.

#### Scenario: Path with parent segments

- **Given** the folder `C:\b` exists
- **When** `C:\a\..\b\` is added to a project
- **Then** `C:\b` is stored in the project's list

#### Scenario: Already granted

- **Given** `C:\b` is already in the list
- **When** `c:\B` is added
- **Then** the list still holds one entry for it

### Requirement: A missing path is not granted

The system SHALL answer `add` for a path that does not exist on the server with a warning and SHALL NOT add it.

#### Scenario: Folder not there yet

- **Given** `/srv/later` does not exist
- **When** the tool runs `add` with `/srv/later`
- **Then** the reply warns that the path does not currently exist, and the project's list is unchanged

### Requirement: Relative paths are refused

The system SHALL refuse to grant a path that is not fully qualified, and the tool SHALL report the reason.

#### Scenario: Relative folder

- **Given** a relative path `shared` that exists under the server's working directory
- **When** the tool runs `add` with `shared`
- **Then** the reply is an error saying it is not an absolute path, and nothing is stored

### Requirement: Filesystem roots are refused

The system SHALL refuse to grant the root of a drive or file system, including a path that resolves to one.

#### Scenario: Drive root

- **Given** a Windows server
- **When** the tool runs `add` with `C:\`
- **Then** the reply is an error asking for a folder inside it, and nothing is stored

#### Scenario: Resolves to the root

- **Given** the folder `/srv` exists on a Linux server
- **When** the tool runs `add` with `/srv/..`
- **Then** it is refused as a root

### Requirement: A grant moves a workspace project to relaxed

The system SHALL change a project's mode from `workspace` to `relaxed` when an external path is granted through `manage_external_paths`, and the reply SHALL name the old and the new mode.

#### Scenario: First grant

- **Given** a project in `workspace` mode
- **When** an existing folder is granted
- **Then** the mode is `relaxed`, and the reply says it was `workspace` and is now `relaxed`

### Requirement: A grant keeps strict mode

The system SHALL store a path granted to a project in `strict` mode without changing its mode, so the path stays closed to the project's Kobolds and commands.

#### Scenario: Grant in strict mode

- **Given** a project in `strict` mode
- **When** an existing folder is granted
- **Then** the folder is in the list, the mode is still `strict`, and the reply carries no mode note

### Requirement: Revoking an external path

The system SHALL remove a path from the project's allowed list on `remove`, comparing the resolved full path without regard to letter case, whether or not the path still exists on disk.

#### Scenario: Revoke

- **Given** `C:\b` is in a project's list
- **When** the tool runs `remove` with `c:\B`
- **Then** the entry is gone and the reply says access was revoked

#### Scenario: Not in the list

- **Given** a project whose list does not hold `/srv/x`
- **When** the tool runs `remove` with `/srv/x`
- **Then** the reply says the path was not in the allowed list

#### Scenario: Trailing separator

- **Given** `/srv/x` is in a project's list
- **When** the tool runs `remove` with `/srv/x/`
- **Then** the reply says the path was not in the allowed list, and the entry stays

### Requirement: Revoking keeps the mode

The system SHALL leave a project's sandbox mode unchanged when a path is revoked, even when it was the last one.

#### Scenario: Last path revoked

- **Given** a project in `relaxed` mode with one allowed path
- **When** that path is revoked
- **Then** the list is empty and the mode is still `relaxed`

### Requirement: Security settings are stored with the project

The system SHALL save a project's sandbox mode and allowed external paths in its database record on every grant and revoke, so they survive a server restart.

#### Scenario: Restart

- **Given** a path was granted and the project moved to `relaxed`
- **When** the server restarts
- **Then** the project still has the path and the `relaxed` mode

### Requirement: Older grants are honoured at startup

The system SHALL move every project that is in `workspace` mode and holds allowed external paths to `relaxed` when the server starts, and SHALL leave `strict` projects as they are.

#### Scenario: Workspace project holding grants

- **Given** a stored project in `workspace` mode with one allowed path
- **When** the server starts
- **Then** its mode is saved as `relaxed`

#### Scenario: Strict project holding grants

- **Given** a stored project in `strict` mode with one allowed path
- **When** the server starts
- **Then** its mode is still `strict`

### Requirement: Which commands are sandboxed

The system SHALL run in the project's command sandbox the `run_command` calls of a Kobold working on a project task, the critical verification steps run after a task, and the steps of a project verification.

#### Scenario: Kobold command

- **Given** a Kobold working on a project's task
- **When** it calls `run_command`
- **Then** the command runs with the sandbox's environment and boundary, not the server's

#### Scenario: Verification step

- **Given** a project verification with the step `dotnet build`
- **When** the step runs
- **Then** it runs in the same project sandbox

### Requirement: Commands never see the server's secrets

The system SHALL start a sandboxed command with a clean environment on every operating system: only a fixed list of the server's variables is passed on, covering `PATH`, locale, time zone, terminal and the variables a Windows process needs.

#### Scenario: Provider key on the server

- **Given** the server runs with `ANTHROPIC_API_KEY` and `KOBOLDLAIR_MASTER_KEY` set
- **When** a Kobold's command prints its environment
- **Then** neither variable is there, and `PATH` is

#### Scenario: Empty variable

- **Given** the server's `LANG` is empty
- **When** a command starts
- **Then** `LANG` is not set for it

### Requirement: Home and temp folders per project

The system SHALL point a command's home, application data, XDG and temp variables at folders inside `.sandbox` in the project's KoboldLair folder, creating them when missing.

#### Scenario: Home folder

- **Given** a project whose folder is `/data/projects/todo`
- **When** a command runs for it
- **Then** `HOME` is `/data/projects/todo/.sandbox/home` and `TMPDIR` is `/data/projects/todo/.sandbox/tmp`, and both exist

### Requirement: Package caches per project

The system SHALL keep the npm, NuGet, pip and .NET CLI caches of a project's commands in that project's `.sandbox/home`, never shared with another project.

#### Scenario: Two projects restore packages

- **Given** projects A and B
- **When** each runs `dotnet restore`
- **Then** each one's `NUGET_PACKAGES` is `.sandbox/home/.nuget/packages` in its own project folder

### Requirement: Commands run unattended

The system SHALL set `CI=true`, `DOTNET_CLI_TELEMETRY_OPTOUT=1`, `DOTNET_NOLOGO=1` and `DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1` for every sandboxed command.

#### Scenario: Build tool asks nothing

- **Given** any sandboxed command
- **When** it reads its environment
- **Then** `CI` is `true` and .NET telemetry is opted out

### Requirement: File system boundary with bubblewrap

The system SHALL run a project's command under bubblewrap where bubblewrap works (Linux only), showing it the project's writable folders, a fresh `/tmp`, `/dev` and `/proc`, and the system folders read-only (`/usr`, `/bin`, `/sbin`, `/lib`, `/lib64`, `/etc`, `/opt`).

#### Scenario: Another project's folder

- **Given** a Linux server where bubblewrap runs, and projects A and B
- **When** a command of project A reads project B's folder
- **Then** the folder does not exist for that command

#### Scenario: Writing to a system folder

- **Given** the same server
- **When** a command writes to `/usr/local`
- **Then** the write fails

### Requirement: Folders a command may write

The system SHALL make writable for a bubblewrapped command the project's KoboldLair folder, the source folder of an imported project, and, in `relaxed` mode only, the granted external paths.

#### Scenario: Imported project

- **Given** an imported project in `workspace` mode with the source folder `/src/app`
- **When** a command runs for it
- **Then** its KoboldLair folder and `/src/app` are writable, and its other allowed paths are not visible

#### Scenario: Relaxed project

- **Given** a project in `relaxed` mode with `/srv/shared` granted
- **When** a command runs for it
- **Then** `/srv/shared` is writable too

### Requirement: No network in strict mode

The system SHALL run a bubblewrapped command without network access when the project's mode is `strict`, and with network access in `workspace` and `relaxed`.

#### Scenario: Strict

- **Given** a `strict` project on a server where bubblewrap runs
- **When** its command downloads a package
- **Then** the download fails for lack of a network

#### Scenario: Strict without bubblewrap

- **Given** a `strict` project on a server without bubblewrap, and `RequireCommandSandbox` off
- **When** its command uses the network
- **Then** nothing blocks it

### Requirement: Clean environment only without bubblewrap

The system SHALL run a project's command with the clean environment and no file system or network boundary where bubblewrap does not run, unless `KoboldLair:Security:RequireCommandSandbox` is on. The setting is off by default.

#### Scenario: Windows server

- **Given** a Windows server with default settings
- **When** a Kobold runs a command
- **Then** the command runs with the clean environment and can reach whatever files the server's user can

### Requirement: Refusing commands without a boundary

The system SHALL refuse to run a project's command where bubblewrap does not run and `KoboldLair:Security:RequireCommandSandbox` is on.

#### Scenario: Kobold command refused

- **Given** the setting is on and bubblewrap is not available
- **When** a Kobold calls `run_command`
- **Then** nothing runs, and the tool's error says commands cannot be sandboxed on this server and names the setting

#### Scenario: Project verification step refused

- **Given** the same server
- **When** a project verification runs a step
- **Then** the check fails with exit code -1 and the same reason in its output

#### Scenario: Step after a task refused

- **Given** the same server
- **When** a critical verification step is due after a task
- **Then** the step is skipped with a logged warning and does not count as a failure of the task

### Requirement: Startup warning without a boundary

The system SHALL log a warning at startup when bubblewrap does not run on the server, saying either that commands run with a clean environment only or, with `RequireCommandSandbox` on, that they will be refused.

#### Scenario: Default settings

- **Given** a server without bubblewrap and default settings
- **When** it starts
- **Then** the log warns that commands are not sandboxed and names `KoboldLair:Security:RequireCommandSandbox`

### Requirement: Security state is visible to clients

The system SHALL carry `sandboxMode` and `commandSandbox` in the REST project view, where `commandSandbox` is `bubblewrap` when bubblewrap runs on the server and `environment` otherwise.

#### Scenario: Server without bubblewrap

- **Given** a Windows server
- **When** a client reads `GET /api/v1/projects/{id}`
- **Then** `commandSandbox` is `environment`
