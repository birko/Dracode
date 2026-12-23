---
area: kobold-execution
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair/Agents/HandoffNoteAgent.cs
  - DraCode.KoboldLair/Factories/KoboldFactory.cs
  - DraCode.KoboldLair/Models/Agents/FirstPromptBudget.cs
  - DraCode.KoboldLair/Models/Agents/Kobold.RunHooks.cs
  - DraCode.KoboldLair/Models/Agents/Kobold.cs
  - DraCode.KoboldLair/Models/Agents/KoboldPromptBuilder.cs
  - DraCode.KoboldLair/Models/Agents/KoboldStatistics.cs
  - DraCode.KoboldLair/Models/Agents/KoboldStatus.cs
  - DraCode.KoboldLair/Models/Agents/PlanResume.cs
  - DraCode.KoboldLair/Models/Agents/RunOutcomePolicy.cs
  - DraCode.KoboldLair/Models/Agents/SpecificationWatch.cs
  - DraCode.KoboldLair/Models/Agents/TaskConversationCheckpoint.cs
  - DraCode.KoboldLair/Services/ConversationBudget.cs
shaped-by: [FEATURE-017, FEATURE-026, FEATURE-028, FEATURE-032, FEATURE-033, FEATURE-034, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Kobold execution

## Purpose

A Kobold is the worker agent that carries out one task: it takes the task's plan, writes the code in the task's workspace with an AI model, and ends as done, failed, or unfinished and ready to resume. This area covers creating Kobolds within a project's limit, what a run is told at its start, how it follows its plan, how it stops and resumes, how its ending is judged, and the note a finished task leaves for later ones. Task scheduling (Drake), the live view of runs, and every task that builds on earlier work depend on it.

## Requirements

### Requirement: Parallel Kobold limit per project

The system SHALL refuse a new Kobold for a project when the number of its Kobolds in status Assigned or Working has reached the project's Kobold limit. The project's stored limit applies when there is one, otherwise the `MaxParallelKobolds` default, which is 1.

#### Scenario: Limit reached

- **Given** a project whose Kobold limit is 1 and which has one Working Kobold
- **When** another Kobold is requested for it
- **Then** the check answers that none may be created and a warning lists the active Kobolds

#### Scenario: Finished Kobolds do not count

- **Given** the same project, whose only Kobold is now Done or Failed
- **When** another Kobold is requested
- **Then** the check allows it

### Requirement: One task per Kobold, started once

The system SHALL assign a task only to an Unassigned Kobold and start work only on an Assigned Kobold that has a task description. Any other attempt is refused with an error.

#### Scenario: Second assignment

- **Given** a Kobold that already has a task
- **When** another task is assigned to it
- **Then** the call fails with "Cannot assign task to Kobold" and its current status

#### Scenario: Started twice

- **Given** a Kobold that is Working
- **When** it is told to start again
- **Then** the call fails with "Cannot start working" and nothing runs

### Requirement: No console tools for Kobolds

The system SHALL remove the `ask_user` and `display_text` tools from every Kobold when it is created.

#### Scenario: A new Kobold's tools

- **Given** an agent type whose agent normally holds both console tools
- **When** a Kobold is created with it
- **Then** its model is offered neither `ask_user` nor `display_text`

### Requirement: Plan tools only during a plan run

The system SHALL offer `update_plan_step` and `reflect` only during a run that has a plan, `ask_human` only when such a run has been connected to the question handler, and `modify_plan` only when plan modifications are allowed. All of them are removed when the run ends.

#### Scenario: Run with a plan

- **Given** a task with a plan, a connected question handler and plan modifications not allowed
- **When** its Kobold runs
- **Then** the model is offered `update_plan_step`, `reflect` and `ask_human`, but not `modify_plan`

#### Scenario: Run without a plan

- **Given** a task with no plan
- **When** its Kobold runs
- **Then** none of the four tools is offered

### Requirement: Reuse of a saved plan

The system SHALL reuse the task's saved plan unless that plan is marked failed, and otherwise have the planner create a new plan and save it before work starts. Escalation notes held by the failed plan are carried into the new one.

#### Scenario: Plan in progress

- **Given** a saved plan in progress, at its third step
- **When** the task's next run prepares its plan
- **Then** the saved plan is used and the planner is not called

#### Scenario: Failed plan

- **Given** a saved plan marked failed that holds an escalation note
- **When** the task's next run prepares its plan
- **Then** a new plan is created and saved, with the earlier note first among its notes

### Requirement: Failed plan run replans

The system SHALL mark the plan failed whenever its run fails, including on a failed model call, so the task's next run starts from a newly created plan at its first step.

#### Scenario: Model call fails late in the plan

- **Given** a plan with 4 of 5 steps completed
- **When** the run fails because a model call failed
- **Then** the plan is marked failed, and the next run has a new plan created rather than going on from step 5

### Requirement: Planning failure ends the task's turn

The system SHALL let a planning failure put the Kobold in status Failed before any work, keeping the reason and the model provider's classification of the failure.

#### Scenario: Planner's model call failed

- **Given** a task whose planning failed on a model call
- **When** the failure is recorded on its Kobold
- **Then** the Kobold is Failed with that reason and classification, and it can no longer be started

### Requirement: Turn budget of a plan run

The system SHALL allow a plan run the larger of the maximum turns it was started with and the number of plan steps times `Planning:IterationsPerStep` (default 10). Each time the run is continued after a cut-off reply or a reminder about open steps, that continuation gets the same budget afresh.

#### Scenario: Short plan

- **Given** a maximum of 100 turns and a plan of 2 steps
- **When** the run starts
- **Then** it may take 100 turns

#### Scenario: Long plan

- **Given** a maximum of 100 turns and a plan of 14 steps
- **When** the run starts
- **Then** it may take 140 turns

### Requirement: Conversation budget from the context window

The system SHALL limit the conversation sent on each model call to three characters per token of the model's context window, less a reserve of a quarter of the window, at most 16,384 tokens. Without a `contextWindow` setting for the provider or model, `Limits:DefaultContextWindowTokens` (131,072) applies. A budget the caller already set is kept.

#### Scenario: Default window

- **Given** a provider with no context window configured
- **When** a Kobold is created on it
- **Then** its conversation budget is 344,064 characters

#### Scenario: Budget switched off

- **Given** no provider context window and a default of 0 tokens
- **When** a Kobold is created
- **Then** its conversation has no budget and is sent whole

### Requirement: Basic run of a project task without a plan

The system SHALL run a project task whose Kobold holds no plan, because planning is off or broke unexpectedly, as a basic run. Its prompt holds only the project specification and the task text, no person's decisions are added, and a cancellation does not stop it. Every other run is called plan-aware here, including a run started directly from a folder, which has no plan either.

#### Scenario: Planning switched off

- **Given** a project task with a specification and planning switched off
- **When** Drake runs it
- **Then** the prompt holds the specification and the task, without execution rules or workspace list

#### Scenario: Cancelled basic run

- **Given** a basic run in progress
- **When** its task's run is cancelled
- **Then** the Kobold goes on until the model ends, fails or runs out of turns

### Requirement: Content of the first prompt

The system SHALL start a plan-aware run with a prompt holding, in this order, the execution rules, file placement rules, the state of the workspace, insights from earlier tasks, known module APIs, the project specification, the plan and the task text. Parts with nothing to say, such as insights, module APIs, specification and plan, are left out.

#### Scenario: New workspace

- **Given** a task whose workspace folder does not exist
- **When** its first prompt is written
- **Then** the workspace part says the directory does not exist yet and the Kobold will be creating it

#### Scenario: Insights cannot be read

- **Given** a planning context that throws while insights are gathered
- **When** the prompt is written
- **Then** it is written without insights and the run goes on

### Requirement: File placement rules follow the project

The system SHALL give the Kobold the project's own directory and file placement rules when the analysis provided them, and default rules otherwise. Rules about `.js`, `.ts` and `.css` files are added by the system only for the agent types javascript, typescript, react, angular, html and css.

#### Scenario: C# task without project rules

- **Given** a `csharp` task in a project with no structure rules
- **When** its first prompt is written
- **Then** it names `src/`, `tests/` and `config/` as default folders and says nothing about JavaScript or CSS files

#### Scenario: React task with project rules

- **Given** a `react` task in a project that has file placement rules
- **When** its first prompt is written
- **Then** it lists the project's rules and adds that `.js`, `.ts` and `.css` files must never be in the root folder

### Requirement: Integration protocol for wide tasks

The system SHALL tell a plan-aware run to read every file it will import from before writing any code when the plan names at least 4 different files, or when a "(depends on: …)" clause in the task text names at least 4 dependencies.

#### Scenario: Four dependencies

- **Given** a task whose text ends with "(depends on: api-1, api-2, db-1, ui-1)"
- **When** its first prompt is written
- **Then** it contains the "INTEGRATION TASK PROTOCOL" part

#### Scenario: Small task

- **Given** a task with one dependency and a plan naming 3 files
- **When** its first prompt is written
- **Then** that part is absent

### Requirement: Size limit on the specification in the prompt

The system SHALL cut a specification context longer than 40,000 characters to fit. It cuts the specification's own text and keeps what surrounds it when at least 10,000 characters remain for that text, and otherwise cuts the whole context. A closing line gives the characters shown and names up to 20 omitted sections.

#### Scenario: Long specification

- **Given** a context of 60,000 characters of which 55,000 are the specification's text
- **When** the prompt is written
- **Then** the constraints and notes around the specification are kept, and the specification ends early with a line saying how much was shown and which sections were not

#### Scenario: Context that fits

- **Given** a context of 40,000 characters
- **When** the prompt is written
- **Then** it is included unchanged

### Requirement: Size limit on the workspace list in the prompt

The system SHALL list at most 300 workspace files in a run's first prompt and state how many more exist. Files under `.git`, `node_modules`, `bin`, `obj` or `.vs` are never listed, at any depth.

#### Scenario: Many files

- **Given** a workspace with 450 files outside the ignored folders
- **When** the prompt is written
- **Then** 300 files are listed, followed by "…and 150 more files not listed here to fit this prompt"

### Requirement: Step details shown gradually

The system SHALL show, for a whole-plan run of more than 3 steps, full details with files for the current step, descriptions for the next 2 steps, and only titles for later ones. A plan of 3 steps or fewer shows full details of every open step.

#### Scenario: Five-step plan

- **Given** a new plan of 5 steps
- **When** the first prompt is written
- **Then** step 1 has its description and files, steps 2 and 3 their descriptions, and steps 4 and 5 only a title line

### Requirement: Locations outside the workspace

The system SHALL change the note about creating new directories outside the workspace to match the run: a run holding `ask_human` is told to confirm the location with a person, and a run without it is told not to create one.

#### Scenario: Planned note, run without a plan

- **Given** a specification context whose note tells the Kobold to use `ask_human`, and a run that has no plan
- **When** its prompt is written
- **Then** the note says not to create a new project or directory outside the workspace and does not mention `ask_human`

### Requirement: Specification changes picked up before work

The system SHALL compare the specification file with what the task was assigned before a run's first model call, by content and by the version in `specification.features.json`. On a change it replaces only the specification's text in the task's context, keeping what surrounds it. Text it cannot locate is instead added at the end under its own heading.

#### Scenario: Specification edited after assignment

- **Given** a task assigned with a specification text and project constraints around it
- **When** the specification file is edited before the run starts
- **Then** the run is given the new text with the same constraints

#### Scenario: File cannot be read

- **Given** a specification file that fails to be read
- **When** the run starts
- **Then** the failure is logged and the run goes on with the context it was assigned

### Requirement: Resumed run told of a new specification

The system SHALL give a run resumed from a saved conversation the current specification, marked as replacing the older one, when no user message in that conversation holds the current text or its fingerprint.

#### Scenario: Changed while stopped

- **Given** a stopped task whose conversation holds an older specification
- **When** it resumes
- **Then** its resume message opens with "The project specification changed while this task was stopped" and the current text

#### Scenario: Already told

- **Given** a saved conversation that already holds the current specification
- **When** the task resumes
- **Then** nothing about the specification is added

### Requirement: Steps followed as they are marked

The system SHALL follow the plan's current step as the model marks steps, start the next step when the current one moves on, and end a whole-plan run once the plan has moved past its last step, without another model call.

#### Scenario: Last step marked

- **Given** a plan whose earlier steps are finished
- **When** the model marks the last step completed
- **Then** the run stops before the next model call and the Kobold is Done

### Requirement: Automatic completion of an unmarked step

The system SHALL complete the current step for the model after a tool turn without an `update_plan_step` call when every file the step names exists, is not empty and was written since the step started, with 2 seconds of tolerance, and the step's expected content is found. A step that names no files is never completed this way.

#### Scenario: Files written, step not marked

- **Given** a current step that names one file to create
- **When** the model writes that file with content and does not mark the step
- **Then** the step is completed with an "Auto-completed by validation" note and the next step starts

#### Scenario: Files from an earlier run

- **Given** a reopened task whose current step's files were all written an hour ago
- **When** the model only reads files in a turn
- **Then** the step stays open

### Requirement: Regular reminder to reflect

The system SHALL add a message asking the model to call `reflect` at every third turn spent on the same step.

#### Scenario: Long step

- **Given** a plan run that stays on one step
- **When** its third, sixth and ninth turns on that step start
- **Then** each time the model is asked for progress, confidence, a decision, blockers and any adjustment

### Requirement: Plan revised during a run

The system SHALL follow a plan that was revised while its run is live from the next turn on, and give the run the revision note before its next model call.

#### Scenario: Revision with a note

- **Given** a running Kobold whose plan is revised with a note
- **When** its next turn starts
- **Then** the note is added as a user message and the run follows the revised plan's current step

### Requirement: Parallel batch works only its steps

The system SHALL give a Kobold assigned some of a plan's steps a prompt naming only those steps and telling it not to change files outside them. Assigned step numbers outside the plan are dropped with a warning.

#### Scenario: Batch of two steps

- **Given** a plan of 5 steps and a Kobold assigned steps 2 and 3
- **When** its prompt is written
- **Then** it says the Kobold executes 2 of the plan's 5 steps while others work on the rest, and lists only steps 2 and 3

### Requirement: Conversation saved for resume

The system SHALL save a whole-plan run's conversation after each finished step and when the run is stopped by a shutdown or cancellation, so that it survives a restart. A parallel batch saves its conversation only when that batch itself asked a person a question.

#### Scenario: Server stopped mid-task

- **Given** a whole-plan run in the middle of a step
- **When** it is cancelled by a shutdown
- **Then** the plan and the conversation up to the start of the interrupted turn are saved, and the Kobold stays Working rather than Failed

#### Scenario: Batch stopped by its sibling's question

- **Given** two parallel batches of a task, one of which asks a person a question
- **When** the other one stops
- **Then** the other saves its plan progress but not its conversation

### Requirement: Resuming a saved conversation

The system SHALL continue a plan run from its saved conversation when the plan is past its first step, or when a decision of this task was answered or timed out. The conversation must have been saved for the same set of steps. Otherwise the run starts with a fresh prompt.

#### Scenario: Restart after two steps

- **Given** a plan with 2 of 5 steps finished and a saved conversation
- **When** the task runs again
- **Then** the saved conversation goes on with a message to continue from step 3 of 5 and not to redo completed steps

#### Scenario: Conversation of another plan size

- **Given** a saved conversation whose step position is beyond the end of the current plan
- **When** the task runs again
- **Then** that saved conversation is deleted and the run starts with a fresh prompt

### Requirement: Position chosen when a plan resumes

The system SHALL start at the first open step when the plan's saved position is past its last step or on a finished step while other steps are open.

#### Scenario: Steps added after the plan was finished

- **Given** a plan of 8 finished steps, to which a revision added an open ninth step while the saved position stayed on step 8
- **When** the task runs again
- **Then** it works on step 9

### Requirement: Unusable saved conversation dropped

The system SHALL delete a saved conversation when the run resumed from it fails on a model call, or finds its provider not configured, before moving past the step it resumed on.

#### Scenario: Provider rejects the conversation

- **Given** a run resumed from a saved conversation at step 3
- **When** its model call fails while still on step 3
- **Then** the saved conversation is deleted and the run fails with the model error

### Requirement: Decisions and escalation notes reach the run

The system SHALL put a person's decisions and the notes of handled escalations ahead of a fresh plan-aware prompt. A run resumed from a conversation is given only those whose tag the conversation does not already hold.

#### Scenario: Fresh start

- **Given** a task with two answered decisions and no saved conversation
- **When** its plan run starts
- **Then** both answers stand before the task prompt under "Decisions made by a person for this task"

#### Scenario: Answer already heard

- **Given** a saved conversation that holds one answer, and a second answer given since
- **When** the task resumes
- **Then** only the second answer is added

### Requirement: Stopping for a person

The system SHALL stop a plan run before its next model call once the task waits on a person. Its plan and progress are kept and the Kobold is left neither done nor failed, even when the plan's last step was finished in the same turn.

#### Scenario: Question in the final turn

- **Given** a run that finishes its last step and asks a person a question in the same turn
- **When** that turn ends
- **Then** the run stops with the Kobold still Working and its plan not marked completed

### Requirement: Cut-off reply continued

The system SHALL go on after a model reply was cut off at the output limit, telling the model to write large files in parts with `write_file` and then `append_to_file`. The cut reply's tool calls are dropped.

#### Scenario: Large file write cut off

- **Given** a run whose model is writing a very large file in one call
- **When** the reply is cut off at the output limit
- **Then** the model is told nothing of that reply was written and is asked to write the file in parts, and the run goes on

### Requirement: Repeated cut-off escalated

The system SHALL stop continuing when a second cut-off comes with no plan step finished since the previous one. With a plan it records a NeedsSplit escalation on the plan, saves it and raises it. Without a plan the run fails.

#### Scenario: Two cuts on one step

- **Given** a plan run whose reply was cut off once
- **When** the next cut-off comes before any step is finished
- **Then** a NeedsSplit escalation says the work asks for more output than one reply holds

#### Scenario: Two cuts without a plan

- **Given** a run without a plan whose reply was cut off once
- **When** its continuation is cut off again
- **Then** the Kobold is Failed with "The model's reply was cut off at its output limit before it finished."

### Requirement: One reminder about open steps

The system SHALL remind the model once per run which steps are open when it ends its turn without a tool call while steps are open. A parallel batch is reminded only of its own steps, and no reminder is given when one of the steps has failed.

#### Scenario: Text-only reply

- **Given** a plan run with step 4 of 5 open
- **When** the model answers with text and no tool call
- **Then** it is told which steps are open and to call a tool to work on step 4

#### Scenario: Still open after the reminder

- **Given** a run that was reminded
- **When** the model ends its turn again with steps open
- **Then** the run ends unfinished

### Requirement: Verdict of a plan run

The system SHALL judge a plan run by its steps, never by the words of the reply. A failed step, or one skipped because a step it depends on failed, makes it Failed. Otherwise an open step leaves the Kobold Working for a later resume, and with none open it is Done. A failed model call or unconfigured provider makes it Failed whatever the steps say.

#### Scenario: One step failed

- **Given** a plan with one failed step and the rest completed
- **When** the run ends
- **Then** the Kobold and the plan are marked failed, and the error names the step and its reason

#### Scenario: Turns used up

- **Given** a plan run with open steps and no failed one
- **When** it uses all its turns
- **Then** the Kobold stays Working and the plan stays in progress

#### Scenario: Step skipped on its own account

- **Given** a plan with one step skipped as not needed and the rest completed
- **When** the run ends
- **Then** the Kobold is Done and the plan is marked completed

### Requirement: Verdict of a run without a plan

The system SHALL count a run without a plan as Done only when the model ended it normally and either called a tool or left a non-empty last reply. An empty reply with no work, running out of turns, a cut-off reply, a missing tool call or another unexpected stop makes it Failed with the reason.

#### Scenario: Empty answer

- **Given** a run without a plan
- **When** the model ends its turn with an empty reply and has called no tool
- **Then** the Kobold is Failed with "The model ended its turn with an empty reply and did no work."

### Requirement: Context window failure explained

The system SHALL name the setting to change when a run fails because its conversation is longer than the model's context window.

#### Scenario: Provider refuses the length

- **Given** a provider that refuses a call as over its context window
- **When** the run ends
- **Then** the Kobold is Failed and its error contains `ContextWindowExceeded` and points to the model's settings or `Limits:DefaultContextWindowTokens`

### Requirement: Stuck Kobolds found by model silence

The system SHALL treat a Working Kobold as stuck when longer than the given timeout has passed since its last model response, or since its start when there was none. Marking it stuck sets it to Failed with the idle time and the threshold; a Kobold in any other status is left alone.

#### Scenario: Long but active run

- **Given** a timeout of 30 minutes and a Kobold working for 2 hours whose last model response was 1 minute ago
- **When** stuck Kobolds are looked for
- **Then** it is not among them

#### Scenario: Silent run

- **Given** the same timeout and a Kobold whose last model response was 31 minutes ago
- **When** it is found and marked stuck
- **Then** it is Failed with "Kobold timed out after 31.0 minutes (threshold: 30 minutes)"

### Requirement: Live events of a run

The system SHALL publish, when an event source is attached, a start event and one terminal event for every run under a single run id, and close the stream. The terminal event is `run_completed` for a Done Kobold and `run_error` for any other ending. A caller may set the run id beforehand; otherwise each run gets a new one.

#### Scenario: Run started from outside

- **Given** a caller that set a run id and subscribed to it
- **When** the Kobold finishes as Done
- **Then** the subscriber gets `run_started`, then `run_completed` with completed and total step counts, all under that id

#### Scenario: Run left unfinished

- **Given** a plan run that ends with steps still open
- **When** it ends
- **Then** the terminal event is `run_error` with "Run ended with status Working"

### Requirement: Tool calls in the live events

The system SHALL publish each tool call of a plan-aware run with its name and full input, and its result cut to the first 500 characters.

#### Scenario: Long tool result

- **Given** a watched run
- **When** a tool returns 2,000 characters
- **Then** the `tool_call_result` event holds the first 500 characters followed by "..."

### Requirement: Handoff note of a finished task

The system SHALL write a handoff note from the finished task's text, its plan's step outputs and its change, using one model call without tools. The note keeps the sections Interface, Choices, Unfinished or fragile, and Do not redo; an empty section reads "None." and the note is cut at 4,000 characters.

#### Scenario: Usable reply

- **Given** a model reply with an introduction, an Interface section and an empty Choices section
- **When** the note is made from it
- **Then** the introduction is dropped, Interface is kept and Choices reads "None."

#### Scenario: No usable reply

- **Given** a model call that fails, or a reply with none of the four headings
- **When** the note is made
- **Then** a warning is logged and no note is returned

### Requirement: Interface part of a handoff note

The system SHALL provide a note's Interface section on its own, cut at 1,500 characters, and provide nothing when that section is missing, empty or only says "None".

#### Scenario: Nothing exposed

- **Given** a note whose Interface section reads "None."
- **When** its interface part is requested
- **Then** nothing is returned
