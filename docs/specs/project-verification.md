---
area: project-verification
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Services/VerificationCheckRunner.cs
  - DraCode.KoboldLair.Server/Services/WyvernVerificationService.cs
  - DraCode.KoboldLair/Agents/Tools/RetryVerificationTool.cs
  - DraCode.KoboldLair/Agents/Tools/SkipVerificationTool.cs
  - DraCode.KoboldLair/Agents/Tools/ViewVerificationReportTool.cs
  - DraCode.KoboldLair/Models/Agents/VerificationStepDefinition.cs
  - DraCode.KoboldLair/Models/Projects/VerificationCheck.cs
  - DraCode.KoboldLair/Models/Projects/VerificationStatus.cs
  - DraCode.KoboldLair/Services/VerificationFixTasks.cs
  - DraCode.KoboldLair/Services/VerificationShell.cs
shaped-by: []
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Project verification

## Purpose

When every task of a project is finished, KoboldLair checks the project as a whole before calling it complete: it runs build, test and similar commands in the project's code folder, writes a report, and either completes the project, files fix tasks and sends it back to work, or gives up and tells the person. Project owners rely on it for the final verdict, Drake picks up the fix tasks it files, and Dragon's Warden shows, resets and skips it from the chat.

## Requirements

### Requirement: Finished projects are picked up automatically

The system SHALL, every 30 seconds, start verification for each project whose status is `AwaitingVerification` and whose execution state is `Running`.

#### Scenario: A finished project

- **Given** a project in `AwaitingVerification` with execution state `Running`
- **When** the next 30-second cycle runs
- **Then** its verification starts, its verification status becomes `InProgress` and its start time is recorded

#### Scenario: A paused project

- **Given** a project in `AwaitingVerification` with execution state `Paused`, `Suspended` or `Cancelled`
- **When** a cycle runs
- **Then** no verification starts for it

### Requirement: Up to three projects are verified at once

The system SHALL run at most 3 project verifications at the same time, without one project's run delaying the others beyond that limit, and SHALL never run two verifications of the same project at once.

#### Scenario: A long build in one project

- **Given** one project's build is still running
- **When** a later cycle finds another project in `AwaitingVerification`
- **Then** the other project's verification starts, and the first project's is not started again

#### Scenario: A fourth project

- **Given** 3 projects are being verified
- **When** a fourth is picked up
- **Then** it waits until one of the three ends

### Requirement: An unfinished verification runs again after a restart

The system SHALL keep a project in `AwaitingVerification` while its checks run, so a project whose verification was cut off by a crash is verified again from the first check after the restart.

#### Scenario: Server killed during a check

- **Given** a project in `AwaitingVerification` with verification status `InProgress`
- **When** the server process is killed and started again
- **Then** a later cycle runs all its checks from the start

### Requirement: Checks come from Wyrm's recommendation

The system SHALL take the checks to run from `VerificationSteps` in the project's `wyrm-recommendation.json` when that file exists and gives a list, and SHALL run every step in the listed order, also after one has failed.

#### Scenario: Two listed steps

- **Given** a recommendation listing a `build` step and then a `test` step
- **When** the project is verified and the build fails
- **Then** the test step still runs, and both appear in the report

### Requirement: Checks are detected when none were recommended

The system SHALL choose default checks itself when the project has no `wyrm-recommendation.json`, or when that file sets `VerificationSteps` to null. A missing or empty list in the file does not count as null.

#### Scenario: No recommendation file

- **Given** a project with no `wyrm-recommendation.json` and a `Cargo.toml` at the top of its code folder
- **When** it is verified
- **Then** `cargo build` and `cargo test` are run

### Requirement: Default checks per technology

The system SHALL detect .NET, Node.js, Python, Go, Rust, Java and C++ and add that technology's commands: the build as `Critical`, the tests as `High`, each with a 600-second limit. Python gets tests only and C++ a build only. Every matching technology contributes its checks.

#### Scenario: A .NET and Node.js project

- **Given** no recommendation, and a `.slnx` file and a `package.json` at the top of the code folder
- **When** checks are detected
- **Then** they are `dotnet build`, `dotnet test`, `npm run build` and `npm test`

#### Scenario: Other technologies

- **Given** no recommendation, and one of `requirements.txt`, `go.mod`, `pom.xml` or `CMakeLists.txt`
- **When** checks are detected
- **Then** they are `pytest`; `go build ./...` and `go test ./...`; `mvn compile -q` and `mvn test -q`; or `cmake --build . --config Release`

### Requirement: Detection reads the stack and top-level files

The system SHALL match a technology when a recommended stack entry contains one of its keywords (any case), when a recommended language equals its name, or when a file directly in the code folder ends with one of its known file names. Subfolders are not searched.

#### Scenario: Project file in a subfolder

- **Given** no recommendation, and the only `package.json` is in `web/`
- **When** checks are detected
- **Then** Node.js is not matched

### Requirement: A project without checks completes unverified

The system SHALL set verification status `Skipped`, store the report "No verification steps configured." and move the project to `Completed` when there is no check to run.

#### Scenario: Empty list of steps

- **Given** a `wyrm-recommendation.json` whose `VerificationSteps` is an empty list, and a .NET project in the code folder
- **When** the project is verified
- **Then** no command runs, no technology is detected, and the project becomes `Completed` with verification status `Skipped`

### Requirement: Checks run in the project's code folder

The system SHALL run each check in the project's `workspace` folder, or in the source folder of an imported project when that folder exists. A step's working directory is taken relative to it.

#### Scenario: Imported project

- **Given** an imported project whose source folder exists, and a step with working directory `api`
- **When** the check runs
- **Then** it runs in `api` under the source folder

#### Scenario: Missing working directory

- **Given** a step whose working directory does not exist
- **When** the check runs
- **Then** it fails with exit code -1 and the output "Error executing check: Working directory not found: ..."

### Requirement: Commands run under bash

The system SHALL run every check's command with `/bin/bash -c` on systems other than Windows and with Git for Windows' bash on Windows. On a Windows machine where no Git bash is found, it SHALL use PowerShell. It never looks for the bash in `System32`.

#### Scenario: Windows with Git installed

- **Given** a Windows server with Git for Windows on the PATH or in the default Program Files folder
- **When** a step with the command `npm ci && npm test` runs
- **Then** it runs under Git's `bin\bash.exe`

#### Scenario: Windows without Git bash

- **Given** a Windows server with no Git bash
- **When** a step runs
- **Then** its command is given to `powershell.exe -NoProfile -Command`

### Requirement: Commands run in the project's sandbox

The system SHALL run each check in the project's command sandbox, with a clean environment (PATH, locale and similar) instead of the server's own. When `KoboldLair:Security:RequireCommandSandbox` is on and the machine cannot isolate commands, the check SHALL not run and SHALL count as failed.

#### Scenario: Secrets are not visible

- **Given** the server has an API key in its environment
- **When** a check runs
- **Then** the command's environment does not contain that key

#### Scenario: Sandbox required but unavailable

- **Given** `RequireCommandSandbox` is on and bubblewrap is not available
- **When** a check is due
- **Then** it fails with exit code -1 and an output saying the command was not run

### Requirement: Each check has a time limit

The system SHALL stop a check's whole process tree after the step's `TimeoutSeconds`, which is 300 when the step gives none. A step with 0 or less uses `KoboldLair:Verification:TimeoutSeconds` (default 600).

#### Scenario: A check that hangs

- **Given** a step with `TimeoutSeconds` 300 and the criterion `exit_code_0`
- **When** its command is still running after 300 seconds
- **Then** it is killed, its exit code is -1, "[TIMEOUT: Process killed after 300s]" ends its output, and the check fails

### Requirement: A step's criterion decides whether it passed

The system SHALL judge a check by its `SuccessCriteria`: `exit_code_0` (the default) needs exit code 0, `contains:<text>` needs the text in the output, and `not_contains:<text>` needs it absent. Standard output and error are searched together, in any case, and the two text criteria ignore the exit code. Any other value means exit code 0.

#### Scenario: Text criterion

- **Given** a step with `contains:All tests passed`
- **When** the command prints "all tests passed" and exits with code 1
- **Then** the check passes

#### Scenario: Unknown criterion

- **Given** a step with the criterion `looks good`
- **When** the command exits with code 2
- **Then** the check fails

### Requirement: Check priorities

The system SHALL read a step's priority as `Critical`, `High`, `Medium` or `Low`, matching case exactly, and SHALL treat a missing or unrecognised priority as `Medium`.

#### Scenario: Priority in lower case

- **Given** a step with priority `critical`
- **When** it is run
- **Then** the check is recorded as `Medium`

### Requirement: Only critical checks block by default

The system SHALL pass a verification when no `Critical` check failed. With `KoboldLair:Verification:RequireAllChecksPassing` set to true (default false), every check SHALL have to pass.

#### Scenario: Failing tests by default

- **Given** the default settings, a passing `Critical` build and a failing `High` test check
- **When** the project is verified
- **Then** verification status is `Passed`, the project becomes `Completed`, and no fix task is filed

#### Scenario: All checks required

- **Given** `RequireAllChecksPassing` is true and the same results
- **When** the project is verified
- **Then** verification status is `Failed`

### Requirement: A report is stored with the project

The system SHALL store a Markdown report with the project, listing for each check its result, command, duration, exit code and output cut at 2000 characters, then a summary with total, passed, failed, critical-failure and high-priority-failure counts. The check results and the start and end times are stored too.

#### Scenario: Long output

- **Given** a check that prints 10,000 characters
- **When** the report is written
- **Then** it shows the first 2000 characters followed by "...", while the stored check result keeps the whole output

### Requirement: A passed project is completed

The system SHALL move a project whose verification passed to `Completed`.

#### Scenario: All checks pass

- **Given** a project in `AwaitingVerification`
- **When** all its checks pass
- **Then** its verification status is `Passed` and its status is `Completed`

### Requirement: A failed verification files fix tasks

The system SHALL, when verification fails, add one task per failed check to the project's `verification-fixes` area (`tasks/verification-fixes-tasks.md` and its JSON file) and move the project back to `InProgress`. Failed checks below `Critical` get a task too.

#### Scenario: Build and lint fail

- **Given** a failed `Critical` build and a failed `Medium` lint check, neither with an earlier fix
- **When** verification ends
- **Then** two unassigned tasks are added, the area is listed among the project's task files, and the project is `InProgress`

### Requirement: What a fix task says

The system SHALL word a fix task "Fix <check type> failure: <command>. Error: <output>", with the output put on one line and cut at 200 characters, and SHALL give it the check's priority, a `Medium` check becoming `Normal`.

#### Scenario: A failed critical build

- **Given** a `Critical` check of type `build` with the command `dotnet build` whose output is 5,000 characters
- **When** its fix task is filed
- **Then** the text starts "Fix build failure: dotnet build. Error: ", holds the first 200 characters of the output followed by "...", and the task is `Critical`

### Requirement: One open fix per check type

The system SHALL not file another fix task for a check type while an earlier fix for that type is not `Done`.

#### Scenario: The earlier fix is still open

- **Given** a "Fix test failure:" task that is not `Done`
- **When** verification runs again and the test check fails
- **Then** no second test fix is added, and the project goes back to `InProgress`

#### Scenario: Two failing checks of one type

- **Given** two steps of type `build` that both fail, with no earlier fix
- **When** fix tasks are filed
- **Then** only the first gets one

### Requirement: Fix filing can be switched off

The system SHALL file no fix tasks when `KoboldLair:Verification:AutoCreateFixTasks` is false (default true). A project whose verification failed then still moves to `Completed`, with verification status `Failed`.

#### Scenario: Automatic fixes off

- **Given** `AutoCreateFixTasks` is false
- **When** a `Critical` build fails
- **Then** no task is added, and the project is `Completed` with verification status `Failed`

### Requirement: Fix rounds are limited

The system SHALL give up on a check that still fails when its check type already has `KoboldLair:Verification:MaxFixRounds` fix tasks (default 3, at least 1), all of them `Done`.

#### Scenario: Fourth failure

- **Given** three finished "Fix build failure:" tasks and the default limit
- **When** the build check fails again
- **Then** no fourth fix is filed, and the check gives up with the reason that it still fails after 3 fix rounds

### Requirement: A fix that changed nothing ends the rounds

The system SHALL give up on a check when all its fixes are `Done` and it fails with the same output as the one quoted in its last fix task. The comparison uses the shortened one-line output.

#### Scenario: Same error after the fix

- **Given** one finished "Fix test failure:" task quoting an error
- **When** the test check fails again with that same error
- **Then** the check gives up at once, although fewer than 3 fixes were made

### Requirement: A command that cannot run gives up at once

The system SHALL give up on a failed check, without filing any fix, when it exited with 127 or 9009, or when its output contains "command not found" or says the command "is not recognized as" a command.

#### Scenario: Missing tool

- **Given** a failing verification whose check runs `mvn compile -q` on a server without Maven
- **When** the check exits with 127
- **Then** no fix task is filed, and the reason says the environment, not the code, needs changing

### Requirement: Giving up fails the project

The system SHALL, when any failed check gives up, file no fix task for any check and move the project to `Failed`. The report gets a "Gave up" section naming each such check and reason, and the project's error message starts "Verification gave up:".

#### Scenario: One hopeless check beside a fixable one

- **Given** a failed build that can still get a fix, and a failed lint check whose tool is missing
- **When** verification ends
- **Then** no fix is filed for the build, and the project is `Failed`

### Requirement: The person is told when verification gives up

The system SHALL raise a `verification_failed` notification for the project naming the checks that gave up and why.

#### Scenario: Notification

- **Given** a build check that used up its fix rounds
- **When** the project is set to `Failed`
- **Then** one `verification_failed` notification is added that starts "Verification of <project> gave up:"

### Requirement: An error in verification itself is retried

The system SHALL, when verification fails for a reason other than a check, such as an unreadable recommendation or fix task file, set verification status `Failed` with the report "Verification error: <message>". The project's status stays as it was, so an `AwaitingVerification` project is tried again on a later cycle, with no limit on the number of tries.

#### Scenario: Broken recommendation file

- **Given** a `wyrm-recommendation.json` that is not valid JSON
- **When** the project is verified
- **Then** the report shows the parse error, no fix task or notification is made, and the project is tried again on a later cycle

### Requirement: A server stop counts as a failed check

The system SHALL end a running check when the server shuts down gracefully, record it and the checks after it as failed with exit code -1, and conclude the verification from those results.

#### Scenario: Shutdown during the build

- **Given** a `Critical` build check is running and its type has no earlier fix
- **When** the server is stopped gracefully
- **Then** the build is recorded as failed with an output starting "Error executing check:", a fix task quoting that is filed, and the project goes to `InProgress`

### Requirement: Listing projects that need verification

The system SHALL list, through the `retry_verification` tool with action `list`, every project that is in `AwaitingVerification` or whose verification status is `Failed`, with its name, status and verification status.

#### Scenario: Nothing waits

- **Given** no such project
- **When** Warden calls `retry_verification` with action `list`
- **Then** the answer is that no projects await verification

### Requirement: Resetting a verification

The system SHALL, through `retry_verification` with action `run`, clear a project's verification status, times, report and check results so the next cycle verifies it afresh. This SHALL be refused unless the project is in `AwaitingVerification`. A project is named by its id or its name, in any case.

#### Scenario: Reset after an internal error

- **Given** a project in `AwaitingVerification` with verification status `Failed`
- **When** action `run` names it
- **Then** its verification status is `NotStarted`, and the answer says it will be processed within 30 seconds

#### Scenario: A project that gave up

- **Given** a project in status `Failed` after its verification gave up
- **When** action `run` names it
- **Then** the reset is refused and nothing changes

### Requirement: Asking for the verification status

The system SHALL answer `retry_verification` with action `status` with the project's verification status, when it last finished, and the first 500 characters of its report. An unknown project is answered as not found.

#### Scenario: Failed verification

- **Given** a project whose verification status is `Failed` and whose report is longer than 500 characters
- **When** action `status` names it
- **Then** the answer shows `Failed`, the end time in UTC and the shortened report, and points to action `run` and to `view_verification_report`

### Requirement: Reading the full report

The system SHALL return a project's stored report in full through the `view_verification_report` tool, and SHALL say so when there is none yet or the project is not found.

#### Scenario: Not verified yet

- **Given** a project that has not been verified
- **When** `view_verification_report` names it
- **Then** the answer says no verification report is available and that verification may not have run yet

### Requirement: Skipping verification

The system SHALL, through the `skip_verification` tool, set verification status `Skipped` with the report "Verification skipped by user." and move the project to `Completed` without running checks. This SHALL be refused unless the project is in `AwaitingVerification`.

#### Scenario: Skipped by the person

- **Given** a project in `AwaitingVerification`
- **When** `skip_verification` names it
- **Then** the project is `Completed` with verification status `Skipped`

#### Scenario: Project still in progress

- **Given** a project in `InProgress`
- **When** `skip_verification` names it
- **Then** the skip is refused and the project does not change
