---
area: implementation-planning
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair/Agents/CoherenceCheckAgent.cs
  - DraCode.KoboldLair/Agents/KoboldPlannerAgent.cs
  - DraCode.KoboldLair/Agents/PlanningFailedException.cs
  - DraCode.KoboldLair/Agents/Tools/CreateImplementationPlanTool.cs
  - DraCode.KoboldLair/Agents/Tools/ModifyPlanTool.cs
  - DraCode.KoboldLair/Agents/Tools/ToolArguments.cs
  - DraCode.KoboldLair/Agents/Tools/UpdatePlanStepTool.cs
  - DraCode.KoboldLair/Data/Entities/PlanEntity.cs
  - DraCode.KoboldLair/Data/Repositories/Sql/SqlPlanRepository.cs
  - DraCode.KoboldLair/Models/Agents/KoboldImplementationPlan.cs
  - DraCode.KoboldLair/Models/Agents/PlanningContextGatherer.cs
  - DraCode.KoboldLair/Models/Agents/ProjectImplementationSummary.cs
  - DraCode.KoboldLair/Services/KoboldPlanService.cs
  - DraCode.KoboldLair/Services/LegacyPlanJson.cs
  - DraCode.KoboldLair/Services/PlanCoherence.cs
  - DraCode.KoboldLair/Services/PlanFileFilterService.cs
  - DraCode.KoboldLair/Services/ProjectImplementationService.cs
  - DraCode.KoboldLair/Services/SharedPlanningContextService.cs
  - DraCode.KoboldLair/Services/StepFileEvidence.cs
shaped-by: [FEATURE-017, FEATURE-028, FEATURE-032, FEATURE-034, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Implementation planning

## Purpose

Before a worker (a Kobold) starts a task, a planner agent turns the task into a short list of concrete steps, each naming the files it creates or changes. This capability creates that plan, stores it so a stopped run can resume, records the outcome of each step, revises the plan when it stops working, and shares what one task did with the planners of other tasks. Kobold execution, escalation routing, crash recovery and the plan views all depend on it.

## Requirements

### Requirement: Planner is read-only

The system SHALL give the planner only `create_implementation_plan`, `list_files`, `read_file` and `search_code`, working in the task's own workspace and its allowed external paths.

#### Scenario: Task on a feature worktree

- **Given** a task that runs in its own feature worktree
- **When** its plan is made
- **Then** the planner's file tools read that worktree, and it holds no tool that writes, deletes, moves or runs anything

### Requirement: Planner turn limit

The system SHALL allow the planner 8 turns to produce a plan, and 8 turns to produce a revision.

#### Scenario: Reading before planning

- **Given** a task that changes existing files
- **When** the planner is asked for a plan
- **Then** it may spend turns reading files as long as it submits the plan within 8 turns

### Requirement: Missing plan is asked for once more

The system SHALL remind a planner that answered without submitting a plan exactly once, and SHALL fail the planning when the second answer has no plan either.

#### Scenario: Plan after the reminder

- **Given** a planner that answered with text only
- **When** it is told that a plan is the only answer the task takes and then submits one
- **Then** that plan is used

#### Scenario: Two answers without a plan

- **Given** a planner that answered without a plan twice
- **When** the second answer ends
- **Then** planning fails with "The planner answered without a plan twice: it never called create_implementation_plan.", and no stand-in plan is made

### Requirement: Failed planner model call fails planning

The system SHALL fail planning when the planner's model call fails or its provider is not configured, carrying the provider's failure classification.

#### Scenario: Provider error

- **Given** a planner whose provider returns an error
- **When** a plan is requested
- **Then** planning fails with "The planner's model call failed: ..." and the classification of the failure, so the caller can tell a transient cause from a permanent one

#### Scenario: Provider not configured

- **Given** a planner whose provider has no usable configuration
- **When** a plan is requested
- **Then** planning fails with "The planner's provider is not configured"

### Requirement: Plan needs at least one step

The system SHALL refuse a submitted plan that has no steps, and SHALL number the steps of an accepted plan from 1 in the order given.

#### Scenario: Empty plan

- **Given** a planner calling `create_implementation_plan`
- **When** `steps` is an empty array
- **Then** the tool answers "Error: At least one step is required in the implementation plan" and no plan is recorded

#### Scenario: Step without a title

- **Given** a submitted plan whose second step has no title
- **When** the plan is accepted
- **Then** that step is named "Step 2"

### Requirement: Concurrent planning runs stay separate

The system SHALL give each planning run only the plan submitted within that run.

#### Scenario: Two tasks planned at once

- **Given** two tasks being planned at the same time
- **When** both planners submit a plan
- **Then** each task gets its own planner's plan

### Requirement: Steps are ordered by file dependency

The system SHALL reorder a new plan when a step modifies a file that a later step creates, renumber the steps, and note the violations in the plan's execution log.

#### Scenario: File used before it exists

- **Given** a submitted plan whose step 1 modifies `app.ts` and whose step 2 creates `app.ts`
- **When** the plan is accepted
- **Then** the creating step becomes step 1, the modifying step becomes step 2, and the log records the violation and the reordering

#### Scenario: Valid order

- **Given** a plan in which no step modifies a file created later
- **When** the plan is accepted
- **Then** its order is kept

### Requirement: Plan records the specification it was made for

The system SHALL store with a new plan the specification's version and content hash, and the task's feature.

#### Scenario: Plan for a feature task

- **Given** a specification at version 3 and a task that belongs to a feature
- **When** the plan is created
- **Then** the plan carries version 3, that specification's content hash and the feature's id, name and description

### Requirement: Planner is told what the workspace holds

The system SHALL give the planner the list of files already in the workspace, except those in `.git`, `node_modules`, `bin`, `obj` and `.vs` folders, and tell it to plan them as modifications.

#### Scenario: Existing files

- **Given** a workspace that holds `src/app.cs`
- **When** a plan is requested
- **Then** the planner's prompt lists `src/app.cs`, with its known purpose when one is recorded

#### Scenario: Workspace cannot be read

- **Given** gathering the workspace state fails
- **When** a plan is requested
- **Then** planning goes on without the parts that were not gathered

### Requirement: Files in use are flagged

The system SHALL mark workspace files as in use when they belong to the current plan step of any agent registered as active in the project, the task being planned included, and advise the planner to avoid them.

#### Scenario: Another task is editing a file

- **Given** another active agent in the project whose current step modifies `src/api.cs`
- **When** a plan is requested for a workspace that holds that file
- **Then** `src/api.cs` is listed with an "in use" mark

### Requirement: Planner sees existing module APIs

The system SHALL give the planner the public signatures found in the workspace's `.ts`, `.js`, `.cs` and `.py` files, from at most 30 files and 20 signatures a file, leaving out test files and test folders.

#### Scenario: TypeScript module

- **Given** a workspace file `src/store.ts` with exported functions
- **When** a plan is requested
- **Then** its `export` lines are listed under `src/store.ts`, each cut at 120 characters

#### Scenario: Test file

- **Given** a workspace holding `src/store.test.ts` and `tests/helper.ts`
- **When** a plan is requested
- **Then** neither file's signatures are listed

### Requirement: Module APIs are shared across branches

The system SHALL record a completed step's `.ts`, `.js`, `.cs` and `.py` signatures for the whole project and give them to later planners, with the planner's own workspace winning for the same path.

#### Scenario: API written on another feature branch

- **Given** a task on one feature branch completed a step that wrote `src/auth.ts` with exports
- **When** a task on another branch, whose workspace lacks that file, is planned
- **Then** the planner is given the signatures of `src/auth.ts`

### Requirement: Related plans are offered as examples

The system SHALL show the planner up to 3 plans of other tasks in the project that are completed or in progress and touch a file present in the workspace, those with the largest overlap first.

#### Scenario: Earlier plan on the same files

- **Given** a completed plan of another task that modified `src/api.cs`, which is in the workspace
- **When** a plan is requested
- **Then** the prompt names that plan with its status, step count and first 5 step titles

### Requirement: Planner learns from similar tasks

The system SHALL show the planner up to 3 successful tasks of the same agent type with their steps, iterations and duration, adding tasks from other projects held in memory when the project has fewer than 3.

#### Scenario: New project

- **Given** a project with no finished `csharp` task and another recently used project with one
- **When** a `csharp` task is planned
- **Then** the other project's task is shown as an insight

#### Scenario: Failed tasks

- **Given** a task of the same agent type that failed
- **When** a plan is requested
- **Then** the failed task is not shown

### Requirement: Averages cover the current server run

The system SHALL give the planner the average steps, iterations, duration and success rate of an agent type, counted only from tasks finished since the server started.

#### Scenario: After a restart

- **Given** a server that has just restarted
- **When** the first task is planned
- **Then** no learned averages are given, although the project's stored task insights are still used

### Requirement: Planner is bound by project constraints

The system SHALL list the project's constraints in the planner's prompt as rules that no step may violate.

#### Scenario: Constraint set

- **Given** a project with the constraint "no external libraries"
- **When** a plan is requested
- **Then** the prompt lists it under "PROJECT CONSTRAINTS (MUST NOT VIOLATE)"

### Requirement: Default file rules follow the agent type

The system SHALL, when the project has no directory or file-location guidelines, give web file rules only to web agent types and general rules (`src/`, `tests/`, `config/`) to all others.

#### Scenario: Python task

- **Given** a project without structure guidelines
- **When** a `python` task is planned
- **Then** the prompt suggests `src/`, `tests/` and `config/`, and no `js/` or `css/` folder

#### Scenario: React task

- **Given** the same project
- **When** a `react` task is planned
- **Then** the prompt gives the HTML, JavaScript and CSS placement rules

### Requirement: Revision keeps completed steps

The system SHALL, when a plan is revised after an escalation, keep every completed step, replace all other steps with the planner's new ones as pending, and continue after the completed steps.

#### Scenario: Wrong approach after two steps

- **Given** a 5-step plan with steps 1 and 2 completed and an escalation that the approach is wrong
- **When** the planner submits a revision with 2 steps
- **Then** the plan has 4 steps, the first 2 still completed, the plan is in progress and the next step to run is step 3

### Requirement: Revision without a plan changes nothing

The system SHALL leave the existing plan unchanged when the planner submits no revised plan, and report that there is no revision.

#### Scenario: Planner answers with text only

- **Given** a plan being revised
- **When** the planner ends without calling `create_implementation_plan`
- **Then** no revised plan is returned and the steps of the existing plan stay as they were

### Requirement: Plan is stored in the database and as files

The system SHALL save each plan as a row in the `plans` table and as `{name}-plan.json` and `{name}-plan.md` in the project's `kobold-plans` folder, listed by task in `plan-index.json`.

#### Scenario: New plan saved

- **Given** a plan for a registered project
- **When** it is saved
- **Then** the row, both files and the index entry exist, and the Markdown file shows status, progress, steps and the last 20 log entries

#### Scenario: Database write fails

- **Given** a database that refuses the write
- **When** a plan is saved
- **Then** a warning is logged and the plan files are still written

### Requirement: Plan file names are readable

The system SHALL name a plan's files from the task's bracketed tag and description words, adding words only while the name stays within 40 characters, plus a 4-character hash of the task id, and keep that name for the plan's life.

#### Scenario: Tagged task

- **Given** a task described as "[frontend-1] Create user auth"
- **When** its plan is first saved
- **Then** the file name is `frontend-1-create-user-auth-` followed by the 4-character hash and `-plan.json`

### Requirement: Rapid plan saves are combined

The system SHALL combine queued saves of one plan into a single write of the latest state after `KoboldLair:Planning:PlanSaveDebounceIntervalMs` (default 2500 ms), while an explicit immediate save is written at once and never overwritten by an older queued copy.

#### Scenario: Several steps marked quickly

- **Given** two step updates of one plan within the interval
- **When** the interval ends
- **Then** the plan is written once, with both updates

#### Scenario: Immediate save after a queued one

- **Given** a queued save and then an immediate save of a revised plan
- **When** the queued write runs
- **Then** it writes the revised plan

### Requirement: Loading returns the newest plan

The system SHALL load a plan from its waiting save first, then the database, then the plan files.

#### Scenario: Save still waiting

- **Given** a plan change that is queued but not yet written
- **When** the plan is loaded
- **Then** the queued version is returned

#### Scenario: Not in the database

- **Given** a plan that exists only as a file listed in the index
- **When** it is loaded
- **Then** the file's plan is returned

### Requirement: Plan files survive an interrupted write

The system SHALL replace plan files, the plan index, conversation checkpoints and `planning-context.json` as a whole, and rebuild an unreadable index from the plan files.

#### Scenario: Damaged index

- **Given** a `plan-index.json` that cannot be parsed
- **When** a plan or checkpoint is looked up
- **Then** the index is rebuilt from the `*-plan.json` files, leaving out and logging any that cannot be read

### Requirement: Plans in the older format still load

The system SHALL read plans stored in the earlier KoboldLair format, converting renamed fields and text error categories.

#### Scenario: Old error category

- **Given** a stored plan whose step has `lastErrorMessage` and the error category "Unknown"
- **When** it is loaded
- **Then** the plan loads with the message as the step's error and the category unset

### Requirement: Parallel batches merge into one plan

The system SHALL save a parallel batch's copy of a plan by merging only that batch's steps, and its new log entries, reflections and escalations, into the stored plan, and mark the plan completed once every step has succeeded.

#### Scenario: Two batches finish

- **Given** a plan whose steps are split between two batches
- **When** each batch saves its completed steps
- **Then** the stored plan holds both batches' steps and is Completed

#### Scenario: One batch fails

- **Given** a batch whose copy is marked failed
- **When** it saves
- **Then** the stored plan is Failed with that batch's error

### Requirement: Conversation checkpoint is kept beside the plan

The system SHALL save a task's conversation as `{name}-context.json` with the step position, trimmed to 50 messages, and convert checkpoints in the older format when they are resumed.

#### Scenario: Long conversation

- **Given** a run whose conversation has 80 messages
- **When** a checkpoint is saved
- **Then** at most 50 messages are kept

#### Scenario: Save fails

- **Given** a checkpoint that cannot be written
- **When** the save is attempted
- **Then** a warning is logged and the run goes on

### Requirement: Step status is reported by number

The system SHALL let a worker mark a step `completed`, `failed` or `skipped` with `update_plan_step`, accepting the step number as `3`, `3.0` or `"3"`, and answer with the plan's progress and the next open step.

#### Scenario: Step number as text

- **Given** a 5-step plan
- **When** the worker sends `step_index` "3" and status `skipped`
- **Then** step 3 is skipped and the reply shows the progress

#### Scenario: Step does not exist

- **Given** a 5-step plan
- **When** the worker sends `step_index` 9
- **Then** the reply is "Error: Step 9 does not exist. Valid steps are 1 to 5." and nothing changes

#### Scenario: Not a whole number

- **Given** any plan
- **When** `step_index` is 2.5
- **Then** the reply is an error saying that `step_index` must be a whole number

### Requirement: Completed step must have its files

The system SHALL refuse to mark a step completed while a file it names is missing, empty or, in a file of up to 4096 bytes, only white space.

#### Scenario: Missing file

- **Given** a step that creates `src/user.cs`, which does not exist
- **When** the worker marks the step completed
- **Then** the reply says the step is not completed because `src/user.cs` does not exist, and the step keeps its status

### Requirement: Step failure is retried when transient

The system SHALL put a step reported failed back to pending, up to 3 times, unless its reason is empty or matches a known permanent error, and fail it for good otherwise.

#### Scenario: Timeout

- **Given** a step with no retries used
- **When** the worker marks it failed with "connection timeout"
- **Then** the step is pending again and the reply shows retry attempt 1/3

#### Scenario: Permanent error

- **Given** the same step
- **When** the worker marks it failed with "syntax error in config"
- **Then** the step is failed at once

#### Scenario: Retries used up

- **Given** a step already retried 3 times
- **When** it fails again with "connection timeout"
- **Then** it is failed with an error saying the 3 retries are exhausted

### Requirement: Dependent steps are skipped after a failure

The system SHALL skip each later pending step that creates or modifies a file the finally failed step was to create or modify.

#### Scenario: Shared file

- **Given** step 2 creates `api.ts` and step 4 modifies it
- **When** step 2 fails for good
- **Then** step 4 is skipped with a reason starting "Blocked: dependency on failed step 2", and the reply lists it

#### Scenario: Failed step names no files

- **Given** a step without files
- **When** it fails for good
- **Then** no other step is skipped

### Requirement: Failed plan is not reported as complete

The system SHALL tell the worker which steps did not succeed when no open step is left, and that the task will end as failed.

#### Scenario: One failed step left

- **Given** a plan whose step 2 failed and every other step is completed
- **When** the last open step is marked completed
- **Then** the reply names step 2 and says the task will end as failed unless that work is still done

### Requirement: Coherence check is optional

The system SHALL run the check of later steps only when `KoboldLair:Planning:CoherenceCheck` is on (default off), after a step fails for good, is skipped, or completes with a file that a later open step touches or names.

#### Scenario: Independent step completes

- **Given** the check is on and a completed step whose files no later step uses
- **When** the step is marked completed
- **Then** no check is made

#### Scenario: Check gives no usable answer

- **Given** the check is on and its model call fails
- **When** a step is skipped
- **Then** the step update succeeds and the plan stays unchanged

### Requirement: Contradicted later steps are rewritten

The system SHALL rewrite in place the later steps that the coherence check finds contradicted, set them back to pending, and name them to the worker.

#### Scenario: One of four steps affected

- **Given** the check is on, four later steps, and a finished step that produced a different file than planned
- **When** the check finds one later step contradicted
- **Then** that step gets a new description and files, is pending, and the reply says which step was revised and why

### Requirement: Large plan changes are escalated

The system SHALL raise a WrongApproach escalation instead of rewriting when the coherence check would revise a step it already revised, or more than one step and more than half of the steps checked.

#### Scenario: Most of the plan affected

- **Given** the check is on and four later steps
- **When** the check finds three of them contradicted
- **Then** none is rewritten, the escalation is saved on the plan, and its summary starts with "Plan coherence:"

#### Scenario: Same step again

- **Given** a step the check revised once
- **When** the check finds it contradicted again
- **Then** the escalation is raised and the step is left as it is

### Requirement: Plan editing tool is off by default

The system SHALL offer a worker `modify_plan` only when `KoboldLair:Planning:AllowPlanModifications` is on (default off).

#### Scenario: Default settings

- **Given** default planning settings
- **When** a worker runs a plan
- **Then** it is not offered `modify_plan`

#### Scenario: Called by a model with the setting on

- **Given** the setting is on
- **When** a model calls `modify_plan`, whose arguments arrive as JSON values
- **Then** the reply is "Error: Missing or invalid 'operation' parameter." and the plan is unchanged

### Requirement: Shared planning knowledge survives a restart

The system SHALL keep each project's file purposes, module APIs, task counts and newest 100 task insights in `planning-context.json`, saved after completed steps that touched files, after finished tasks that have a plan, and at shutdown.

#### Scenario: Restart

- **Given** a project whose tasks recorded file purposes
- **When** the server restarts and a task is planned
- **Then** the planner is given those purposes

#### Scenario: Unreadable file

- **Given** a `planning-context.json` that cannot be parsed
- **When** the project's context is loaded
- **Then** the file is renamed to `planning-context.json.unreadable` and the project starts with an empty context

### Requirement: Worker file list is narrowed to the plan

The system SHALL reduce a project's file list to the plan's files, files in the same folders, code files in the parent folders, and common configuration and project files.

#### Scenario: Plan touches one folder

- **Given** a file list with `src/api/user.cs`, `src/api/role.cs`, `docs/guide.txt` and `package.json`, and a plan that modifies `src/api/user.cs`
- **When** the list is narrowed
- **Then** `docs/guide.txt` is left out and the other three stay

#### Scenario: Plan without steps

- **Given** a plan with no steps
- **When** the list is narrowed
- **Then** the full list is returned
