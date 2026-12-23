---
area: verify-gate
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair/Agents/CheckerAgent.cs
  - DraCode.KoboldLair/Models/Tasks/AcceptanceReview.cs
  - DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs
  - DraCode.KoboldLair/Orchestrators/TaskCompletionPipeline.cs
  - DraCode.KoboldLair/Services/Checks/CommentChecker.cs
  - DraCode.KoboldLair/Services/Checks/ConventionsChecker.cs
  - DraCode.KoboldLair/Services/Checks/CorrectnessChecker.cs
  - DraCode.KoboldLair/Services/Checks/IntentChecker.cs
  - DraCode.KoboldLair/Services/Checks/TaskChecks.cs
  - DraCode.KoboldLair/Services/Checks/TaskMaterial.cs
  - DraCode.KoboldLair/Services/TaskAcceptanceService.cs
shaped-by: [FEATURE-031, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Verify gate for finished tasks

## Purpose

When a Kobold says a task is finished, this gate decides whether the task really becomes Done. It runs the project's critical build steps, holds the work to what the task's own text promises, has checker agents read the change, and then lets the task through, sends it back, asks a person or fails it. It also commits the accepted work. Task scheduling, dependent tasks, the person's decision cards and feature merging all rely on its verdict.

## Requirements

### Requirement: Critical verification steps run before Done

The system SHALL run every verification step of the project's Wyrm recommendation whose priority is exactly `Critical` when a task finishes successfully, before Done is recorded and whether or not the acceptance check is on. Steps of other priorities are not run here.

#### Scenario: A failing build sends the task back

- **Given** a recommendation with the Critical step `dotnet build` and a task whose Kobold finished successfully
- **When** the step exits with code 1
- **Then** the task is not Done; it is reopened with a finding naming the step, its command, the exit code and up to 500 characters of its output

#### Scenario: No critical step

- **Given** a recommendation whose only step has priority `High`
- **When** a task finishes
- **Then** no step runs here and the task goes on to the acceptance check

### Requirement: Verification success criteria

The system SHALL judge a verification step by its success criterion: `contains:<text>` passes when the step's output or error output holds that text, and `exit_code_0` or any other value passes when the exit code is 0.

#### Scenario: Text criterion

- **Given** a Critical step with success criterion `contains:All tests passed`
- **When** the step exits with code 0 but prints no such text
- **Then** the step counts as failed

### Requirement: Where verification steps run

The system SHALL run a step in the root of the feature's worktree when the task has one, else in the Kobold's working folder or the project's workspace. A step's own working directory is relative to that folder.

#### Scenario: Feature task

- **Given** a task of a feature that has a git worktree
- **When** the Critical step `dotnet build` runs
- **Then** it runs in the worktree's root folder, not in the `workspace` folder inside it

### Requirement: Verification steps that cannot be judged are skipped

The system SHALL not count a step as failed when it times out, its folder is missing, the command sandbox refuses it, starting it throws, or its command names a file that does not exist yet. A `build` step using `tsc` is also skipped without a `.ts` file or without `tsconfig.json`. A timeout of 0 or less is treated as 60 seconds.

#### Scenario: A step for a later task's file

- **Given** a Critical step `node server.js` and no `server.js` in the step's folder yet
- **When** an earlier task finishes
- **Then** the step is skipped and does not hold the task

#### Scenario: A step that hangs

- **Given** a Critical step with a 300 second timeout
- **When** it is still running at the timeout
- **Then** a warning is logged and the step does not fail the task

### Requirement: When the acceptance check runs

The system SHALL run the acceptance check on a finished task when `KoboldLair:Verification:TaskAcceptanceEnabled` is true (default false) or when the project's lifecycle layer is switched on. The project's switch is read each time a task finishes.

#### Scenario: Lifecycle layer on, global setting off

- **Given** `TaskAcceptanceEnabled` is false and the project's lifecycle layer is on
- **When** a task finishes
- **Then** the acceptance check runs before the task can be Done

#### Scenario: Both off

- **Given** `TaskAcceptanceEnabled` is false and the project's lifecycle layer is off
- **When** a task finishes and its Critical steps pass
- **Then** the task goes to Done with no acceptance check

### Requirement: Target files must exist and not be empty

The system SHALL fail the check for each target file that is missing or zero bytes long, except an empty `__init__.py`. Target files are those the task's title line names or, when the title names none, those in the first sentence of its description.

#### Scenario: Missing target

- **Given** a task titled `Create the store (src/store.ts)`
- **When** the task finishes and `src/store.ts` is not in the workspace
- **Then** the finding `Target file src/store.ts is missing.` stops the task

#### Scenario: Empty package marker

- **Given** a task whose target is `app/__init__.py`
- **When** the file exists and is empty
- **Then** the target counts as met

### Requirement: What is not read as a target file

The system SHALL not treat as target files framework names such as `Node.js`, `Vue.js` or `Next.js`, paths containing `..`, or paths inside the `Exports:` / `Public API:` clause. A bare file name that matches the end of a path already named is taken as that same file.

#### Scenario: Framework name in a title

- **Given** a task titled `Set up the Node.js server (src/server.ts)`
- **When** it is checked
- **Then** only `src/server.ts` is looked for

### Requirement: Declared exports must be declared

The system SHALL look for each name in the task's `Exports:` or `Public API:` clause as a declaration in its target files. A name declared nowhere in the workspace fails the check; one declared only in another code file is left as a criterion to judge. Exports are not judged while a target file is missing or empty.

#### Scenario: Export missing everywhere

- **Given** a task with target `src/store.ts` and the clause `Exports: loadItems`
- **When** `src/store.ts` exists but no code file declares `loadItems`
- **Then** the finding `Export loadItems is not declared in src/store.ts.` stops the task

#### Scenario: Export found elsewhere

- **Given** the same task
- **When** `loadItems` is declared only in `src/util.ts`
- **Then** the check does not fail on it but asks whether that is where it belongs

### Requirement: Prose criteria are judged, not matched

The system SHALL collect each item of a task's `Must implement:`, `Acceptance criteria:` and `Criteria:` clauses, and any exports clause that text matching cannot settle, as criteria to judge. The intent checker settles them when it runs to its end; otherwise a person must judge them.

#### Scenario: Intent check settles the criteria

- **Given** a task with two acceptance criteria and the lifecycle layer on
- **When** the intent checker runs and reports no finding
- **Then** both criteria count as met and no person is asked about them

#### Scenario: No checkers

- **Given** the acceptance check is on through the global setting and the project's lifecycle layer is off
- **When** a task with acceptance criteria finishes with its files and exports in order
- **Then** the task waits on a person's review listing those criteria

### Requirement: Reopen notes are not read as promises

The system SHALL read a task's text only up to the first `Acceptance check failed (attempt` note when it collects target files, exports and criteria.

#### Scenario: A note quotes another path

- **Given** a reopened task whose note mentions `docs/old.md`
- **When** the task finishes again
- **Then** `docs/old.md` is not required to exist

### Requirement: Checker agents review the finished work

The system SHALL run the registered checkers on a finished task when its own promises held, its workspace is known and the project's lifecycle layer is on. They run in the order `intent` (cost 10), `correctness` (20), `conventions` (25), `comments` (30), and every checker runs even when an earlier one has findings.

#### Scenario: Two checkers find something

- **Given** a finished task with the lifecycle layer on
- **When** the intent and the correctness checkers each report one finding
- **Then** the task is reopened once with both findings

#### Scenario: A broken promise skips the checkers

- **Given** a finished task whose target file is missing
- **When** the acceptance check runs
- **Then** no checker runs and the task is reopened for the missing file

### Requirement: What each checker judges

The system SHALL instruct the intent checker to report missing, wrong or extra behaviour against the task's text and the answers given to its questions; the correctness checker to report likely bugs in the change; the conventions checker to report breaches of recorded conventions and decisions; and the comments checker to report stale or redundant comments the change wrote.

#### Scenario: An answer is part of what was asked

- **Given** a task whose question "Which date format?" was answered "ISO"
- **When** the intent checker runs
- **Then** the question and its answer are in the material it judges against

### Requirement: What the checkers read

The system SHALL give the checkers the files the task touched: paths its text names, files its plan names and files git shows changed. Each file is cut at 12,000 characters and all files together at 48,000. All but the intent checker also get git's diff of uncommitted edits, cut at 24,000. Binary files and paths outside the workspace are left out.

#### Scenario: A very long file

- **Given** a touched file of 30,000 characters
- **When** a checker reads the material
- **Then** it sees the first 12,000 characters followed by `… (cut here)`

#### Scenario: Not under git

- **Given** a workspace that is not in a git repository
- **When** the correctness checker runs
- **Then** its material says there is no diff and shows the touched files

### Requirement: Conventions are checked only while in force

The system SHALL check a change only against the project's active `convention` and `decision` records whose quoted source still appears in the specification. With no such record the conventions check passes without a model call.

#### Scenario: The specification dropped a rule

- **Given** a recorded convention whose quoted line is no longer in `specification.md`
- **When** a task finishes
- **Then** that convention is not enforced

#### Scenario: Nothing recorded

- **Given** a project with no recorded conventions or decisions
- **When** the conventions check runs
- **Then** it passes without calling a model

### Requirement: A checker that cannot run is never a pass

The system SHALL treat a checker with no configured model, a failed call, an empty reply, a reply that is not JSON or a reply without a `findings` list as unable to run. With no blocking finding from the others, the task then goes to a person with `The <name> check could not run` and the reason.

#### Scenario: Broken reply

- **Given** a finished task that every other check passes
- **When** the correctness checker's reply is not valid JSON
- **Then** the task waits on a review card naming the correctness check as not run, and it is not Done

### Requirement: Comment findings never block

The system SHALL treat the comments checker's findings as advisory: they never reopen a task or use an attempt. A task that otherwise passes becomes Done and the findings go to one fix task of kind `advisory` with Low priority. Beside blocking findings they are added to the reopen note as optional; on a review card they are listed under `Noted, not blocking:`.

#### Scenario: Only comment findings

- **Given** a finished task that every blocking check passes
- **When** the comments checker reports two redundant comments
- **Then** the task is Done and one Low-priority fix task lists both

### Requirement: An advisory fix task has a lighter check

The system SHALL hold a fix task of kind `advisory` only to the target files of the task it tidies still being present and not empty. Its exports and criteria are not checked and no checker agent runs on it.

#### Scenario: A tidy-up finishes

- **Given** an advisory fix task that quotes a task with target `src/store.ts`
- **When** it finishes and `src/store.ts` is present and not empty
- **Then** it passes the acceptance check without any checker running

### Requirement: A failed check reopens the task

The system SHALL return a task with unmet promises or blocking findings to Unassigned, add one to its reopen count, and append `Acceptance check failed (attempt n):` with every finding to its text, asking to keep comments and docs consistent. Its saved plan is revised when a planner and a plan exist; a revision that fails does not stop the reopen.

#### Scenario: First failure

- **Given** a task never reopened before
- **When** its check finds a missing export
- **Then** the task is Unassigned, its text ends with the attempt 1 note naming the export, and the change is saved to the task file

### Requirement: Reopening is limited

The system SHALL stop reopening a task automatically once it has been reopened `KoboldLair:Verification:MaxAcceptanceReopens` times (default 2). With the lifecycle layer on and a decision store present, the next failure commits the work and puts the task in Verify, waiting on a person's card that never times out.

#### Scenario: Third failure

- **Given** the default limit and a task already reopened twice, with the lifecycle layer on
- **When** its checks fail again
- **Then** the task is in Verify on a card listing the findings of the earlier attempts and of this one

#### Scenario: Lifecycle layer off

- **Given** the same task in a project with the layer off
- **When** its checks fail again
- **Then** no card is raised; the task fails with an error starting `acceptance check failed after 2 reopen(s)` and a fix task is filed

#### Scenario: Acceptance check off

- **Given** `MaxAcceptanceReopens` set to 5, and both the global setting and the lifecycle layer off
- **When** a task keeps failing a Critical verification step
- **Then** the default of 2 reopens applies, not 5

### Requirement: Reopens draw on the automatic attempt budget

The system SHALL count each automatic reopen as one of the task's automatic attempts, and SHALL not reopen a task whose attempts are used up (`MaxAutomaticAttempts`, default 8). Such a task goes to a person or, when no card can be raised, fails. A person sending a task back does not use an attempt.

#### Scenario: Budget spent

- **Given** a task with 8 automatic attempts used and only one reopen
- **When** its check fails
- **Then** it is not reopened but waits on a card that lists what was tried

### Requirement: Unsettled work waits for a person's review

The system SHALL commit the work of a task with no failure but something no check could settle, then put it in Verify on an Approve / Reject card that never times out. The card lists what could not be checked and what was checked and held.

#### Scenario: Unknown workspace

- **Given** a finished task whose workspace folder cannot be determined
- **When** the acceptance check runs
- **Then** the task waits on a review card saying nothing could be checked

#### Scenario: No decision store

- **Given** a server that keeps no pending decisions
- **When** a task needs a person's review
- **Then** the task fails with an `acceptance check failed` error rather than becoming Done, and no fix task is filed

### Requirement: Approving a review

The system SHALL mark a task in review Done when the person's answer starts with "Approve", in any letter case. Its saved conversation checkpoint is deleted. No handoff note is written and the card's advisory findings are not filed as a fix task.

#### Scenario: Approve with a remark

- **Given** a task waiting on a review card
- **When** the person answers `approve, but rename it later`
- **Then** the task is Done

#### Scenario: Answered while no Drake held the task

- **Given** a review card answered "Approve" while the task's Drake was not loaded
- **When** the Drake next reloads its tasks
- **Then** the answer is applied and the task is Done

### Requirement: Rejecting a review

The system SHALL treat any review answer that does not start with "Approve" as a rejection and reopen the task with the person's words as the unmet criterion, even past the reopen limit. A leading "Reject" is removed from the words.

#### Scenario: Rejected past the limit

- **Given** a task reopened twice under the default limit and waiting on an escalation card
- **When** the person answers `The empty list still crashes`
- **Then** the task is Unassigned again with a note containing `A person rejected the finished work: The empty list still crashes`

### Requirement: Handing a failed task back to the system

The system SHALL offer "Handle it automatically" on a card raised past the reopen limit. That answer fails the task with a permanent error and files a fix task naming what was unmet.

#### Scenario: Person declines to decide

- **Given** a task waiting on such a card
- **When** the person answers "Handle it automatically"
- **Then** the task is Failed and a fix task of kind `acceptance` exists for it

### Requirement: Fix tasks for work that failed

The system SHALL link a fix task to the task it fixes and to its kind, take that task's priority unless another is set, and quote its text without its tag and dependency clause. An acceptance failure's fix is Critical when a finding starts with `Export `, else High. With the lifecycle layer off only kind `acceptance` is filed.

#### Scenario: Missing export

- **Given** a task that failed for good on `Export loadItems is not declared in src/store.ts.`
- **When** its fix task is filed
- **Then** the fix task has kind `acceptance`, priority Critical and no dependencies

#### Scenario: Lifecycle layer off

- **Given** a project with the layer off
- **When** a fix task of kind `failure` is requested
- **Then** none is filed

### Requirement: One standing fix per task and kind

The system SHALL not file a second fix task of the same kind for a task while an earlier one is not Done, or is Done and was last updated no earlier than the failed task.

#### Scenario: The fix itself failed

- **Given** a failed task whose `failure` fix task has also failed
- **When** another `failure` fix is requested for it
- **Then** no new fix task is created

### Requirement: A finished fix reruns the failed task

The system SHALL return a Failed task to Unassigned when a fix task for it is Done and was last updated no earlier than the failure. Its error, retry count and reopen count are cleared. The rerun uses one automatic attempt; a task with none left is not rerun and goes to a person or fails.

#### Scenario: Fix done

- **Given** a Failed task with 2 reopens and 3 automatic attempts used
- **When** its fix task becomes Done and the Drake reloads its tasks
- **Then** the task is Unassigned with 0 reopens and 4 automatic attempts used

### Requirement: Fix tasks are ranked by impact

The system SHALL rank a ready fix task ahead of other ready tasks of the same priority, and among those fixes put first the one whose failed task holds up the most unfinished tasks of its area, directly or through others.

#### Scenario: Two fixes of equal priority

- **Given** two ready High fix tasks, one for a task that five tasks wait on and one for a task nothing waits on
- **When** the next task is picked
- **Then** the first fix is started first

### Requirement: Accepted work is committed

The system SHALL stage all changes and commit them when a task is accepted or handed to a person, in the feature's worktree when it has one, else in the project's repository. The author is `Kobold-<agent type>`. Without git or a repository no commit is made and the task keeps its state.

#### Scenario: Commit message

- **Given** a finished `csharp` task `[api-1] Add the login endpoint`
- **When** it is committed
- **Then** the subject is `feat(csharp): Add the login endpoint` and the body has `Task-Id`, `Agent-Type` and `Priority` lines

#### Scenario: Long title

- **Given** a task title of more than 60 characters
- **When** it is committed
- **Then** the subject holds its first 57 characters and `...`, and the whole title is in the body

### Requirement: A successful commit is recorded on the task

The system SHALL record the commit's SHA and its list of files on the task, and write the SHA to the crash log so that a restart before the next save can still tie the task to its commit.

#### Scenario: Files known to later tasks

- **Given** a task whose commit changed three files
- **When** the commit succeeds
- **Then** the task carries the commit SHA and those three paths

### Requirement: Work that cannot be committed fails the task

The system SHALL mark a task Failed, with its commit flagged as failed, when git cannot commit its work or when a live run that claimed success left no change to commit. A git failure is a permanent error. A task finished by recovery with nothing left to commit stays as it is.

#### Scenario: No change produced

- **Given** a Kobold that reports success without changing any file, in a git project
- **When** its task passes the gate and is committed
- **Then** the task is Failed with `Kobold reported success but workspace produced no diff`

#### Scenario: Git fails

- **Given** a repository where `git commit` fails
- **When** a task's work is committed
- **Then** the task is Failed with a permanent `git commit failed` error

### Requirement: A handoff note is written before the commit

The system SHALL, when handoff notes are enabled, write a note for a task that passed the gate while its changes are still uncommitted, and store it on the task. A note that cannot be written leaves none and does not change the task's state.

#### Scenario: Note fails

- **Given** a task that passed every check
- **When** the model call for the handoff note fails
- **Then** the task stays Done without a note and is still committed

### Requirement: A run ends once for each task

The system SHALL process a task's run end one at a time and ignore a repeat of a state already recorded. A run's end changes nothing on a task that is waiting on a decision or was taken from that Kobold by a cancel or a refinement.

#### Scenario: Run ends while the task waits on a person

- **Given** a task waiting on a person's decision
- **When** its Kobold's run ends as Done
- **Then** the task keeps waiting and nothing is committed

### Requirement: Finished and failed runs are reported

The system SHALL publish a lifecycle event (completed, failed or timed out) when a run's end makes a task Done or Failed, count the outcome for the provider's circuit breaker when the task names a provider, and delete the saved conversation checkpoint. A failure whose error contains "timed out" is reported as timed out.

#### Scenario: Timed-out run

- **Given** a run that failed with an error containing `timed out`
- **When** its end is recorded
- **Then** a timed-out event is published and one failure is counted against its provider

#### Scenario: Refused by the gate

- **Given** a Kobold that reports success
- **When** the acceptance check reopens its task
- **Then** no completed event is published and no provider success is counted

### Requirement: Work finished without a live Kobold passes the same gate

The system SHALL take a task whose plan is complete but which has no live Kobold (after a restart, or when parallel batches finished the plan) through the same verification steps, acceptance check, handoff note and commit before leaving it Done.

#### Scenario: Restart after the last step

- **Given** a task still marked Working after a restart, with a completed plan and no Kobold
- **When** its Drake recovers it and every check passes
- **Then** the task is Done and its uncommitted work is committed under its agent type

#### Scenario: The recovered task belongs to a feature

- **Given** a feature task finished without a live Kobold, whose work is in the feature's worktree
- **When** its acceptance check runs
- **Then** its files are looked for in the project's main workspace, while its verification steps and commit use the worktree
