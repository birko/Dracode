---
area: project-analysis
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Services/WyrmProcessingService.cs
  - DraCode.KoboldLair.Server/Services/WyrmService.cs
  - DraCode.KoboldLair.Server/Services/WyvernProcessingService.cs
  - DraCode.KoboldLair/Agents/AnalysisCutException.cs
  - DraCode.KoboldLair/Agents/ModelCallFailedException.cs
  - DraCode.KoboldLair/Agents/Tools/RetryAnalysisTool.cs
  - DraCode.KoboldLair/Agents/Tools/ViewAnalysisTool.cs
  - DraCode.KoboldLair/Agents/WyrmPreAnalysisAgent.cs
  - DraCode.KoboldLair/Agents/WyvernAgent.cs
  - DraCode.KoboldLair/Factories/WyrmFactory.cs
  - DraCode.KoboldLair/Factories/WyvernFactory.cs
  - DraCode.KoboldLair/Models/Agents/ProjectStructure.cs
  - DraCode.KoboldLair/Models/Agents/WyrmRecommendation.cs
  - DraCode.KoboldLair/Models/Agents/WyvernAnalysis.cs
  - DraCode.KoboldLair/Models/Agents/WyvernAnalysisParts.cs
  - DraCode.KoboldLair/Models/Agents/WyvernRefinementResult.cs
  - DraCode.KoboldLair/Models/Agents/WyvernTask.cs
  - DraCode.KoboldLair/Models/Projects/WorkArea.cs
  - DraCode.KoboldLair/Orchestrators/Wyvern.cs
  - DraCode.KoboldLair/Services/AgentTypeGuide.cs
  - DraCode.KoboldLair/Services/AgentTypeValidator.cs
  - DraCode.KoboldLair/Services/WebStack.cs
shaped-by: [FEATURE-031, FEATURE-032, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Project analysis

## Purpose

Turns an approved specification into work that agents can execute. Wyrm reads the specification first and writes recommendations (languages, stack, agent types, constraints); Wyvern then breaks it into areas and tasks with priorities, dependencies and agent types, and writes the task files. Task execution, verification and the person's views of a project depend on what is produced here, and Wyvern is consulted again when a running task turns out to be wrong.

## Requirements

### Requirement: Wyrm pre-analysis cycle

The system SHALL check every 60 seconds for projects in status `New` whose execution state is `Running`, run Wyrm's pre-analysis on each, and move a project to `WyrmAssigned` when it succeeds. At most 5 projects are pre-analysed at once.

#### Scenario: An approved project is picked up

- **Given** a project in status `New`, execution state `Running`
- **When** the next cycle runs and Wyrm returns a usable recommendation
- **Then** `wyrm-recommendation.json` is written in the project's folder, the project's error message is cleared and its status is `WyrmAssigned`

#### Scenario: A paused project is left alone

- **Given** a project in status `New`, execution state `Paused`
- **When** a cycle runs
- **Then** no model call is made for it and it stays `New`

### Requirement: One analysis per project at a time

The system SHALL start each project's pre-analysis, analysis or re-analysis without waiting for it to end, and SHALL NOT start the same step's work again for a project while it is still going.

#### Scenario: A slow project does not hold up another

- **Given** project A's analysis is still running from an earlier cycle and project B has just reached `WyrmAssigned`
- **When** the next Wyvern cycle runs
- **Then** B's analysis starts and no second analysis of A is started

### Requirement: Wyrm recommendation content

The system SHALL store Wyrm's recommendation as JSON with camelCase names: project id and name, creation time, analysis summary, recommended languages, agent type per area, technical stack, suggested areas, complexity (`Medium` when not given), constraints, out-of-scope items, verification steps and notes.

#### Scenario: Constraints reach the file

- **Given** a specification saying "no external runtime dependencies", which Wyrm lists as a constraint
- **When** the pre-analysis succeeds
- **Then** the text is in `constraints` of `wyrm-recommendation.json`

### Requirement: Wyrm learns from other projects

The system SHALL add to Wyrm's request a summary of task results recorded in other projects for the agent types `coding`, `csharp`, `javascript` and `python`, giving task count, average steps, average duration and success rate. When there are none, or reading them fails, the pre-analysis goes on without the summary.

#### Scenario: Earlier Python work exists

- **Given** another project has recorded results of `python` tasks
- **When** a new project is pre-analysed
- **Then** Wyrm's request carries a "Cross-Project Learning Context" section with a line for `python` tasks

### Requirement: Unusable pre-analysis is never replaced by a default

The system SHALL treat an empty reply, a reply with no JSON object, JSON still invalid after one repair request, or a recommendation without an analysis summary as a failed pre-analysis. The project stays `New` with the reason in its error message and is tried again on a later cycle.

#### Scenario: Recommendation without a summary

- **Given** a `New` project whose Wyrm reply is valid JSON with an empty `AnalysisSummary`
- **When** the pre-analysis ends
- **Then** no new recommendation is written, the status stays `New` and the error message reads "Wyrm pre-analysis failed: Wyrm's recommendation has no analysis summary."

#### Scenario: Broken JSON is repaired once

- **Given** Wyrm's reply holds a JSON object that does not parse
- **When** the system reads it
- **Then** it asks Wyrm once to return the same content as valid JSON, giving the parser's error, and uses the repaired reply if it parses

### Requirement: Three failed pre-analyses fail the project

The system SHALL move a project to `Failed` after 3 failed pre-analyses in a row, with an error message naming the reason and `retry_analysis`. The count is held in memory: a success clears it and a server restart starts it afresh.

#### Scenario: Third failure

- **Given** a `New` project whose last two pre-analyses gave no usable recommendation
- **When** the third gives none either
- **Then** its status is `Failed` and the message starts "Wyrm pre-analysis failed 3 times in a row:"

### Requirement: A failed model call does not count against Wyrm

The system SHALL keep a project `New`, without counting it toward the 3 failures, when Wyrm's model call itself fails or the provider is not configured. Such a call neither raises nor clears the count.

#### Scenario: Provider outage

- **Given** the model provider is down for ten cycles
- **When** each cycle tries a `New` project
- **Then** the project stays `New` with "Wyrm pre-analysis failed: Wyrm's model call failed: …" as its error message and never goes to `Failed` for it

### Requirement: Lasting project records

The system SHALL ask Wyrm to update the project's lasting records (conventions, terms, decisions) only when the project uses the lifecycle layer. The result is merged into the project's own records and is not kept in `wyrm-recommendation.json`.

#### Scenario: Layer on

- **Given** a project with the lifecycle layer on
- **When** Wyrm returns records with its recommendation
- **Then** they are merged into `project-conventions.json` and the project's lifecycle files are refreshed

#### Scenario: Layer off

- **Given** a project with the lifecycle layer off
- **When** it is pre-analysed
- **Then** Wyrm is not asked for records, and any it returns are discarded

### Requirement: Wyvern analysis cycle

The system SHALL check every 60 seconds for `WyrmAssigned` projects that are `Running` and have the Wyvern agent enabled, and analyse them, at most 5 analyses and re-analyses at once. When every area's tasks are written and Wyrm is enabled for the project, its status becomes `Analyzed`.

#### Scenario: Analysis completes

- **Given** a `WyrmAssigned` project with Wyrm and Wyvern enabled
- **When** Wyvern returns a usable breakdown
- **Then** `analysis.json`, `analysis.md` and the task files are written and the status is `Analyzed`

#### Scenario: Wyvern disabled

- **Given** a `WyrmAssigned` project with the Wyvern agent disabled
- **When** a cycle runs
- **Then** it is skipped and stays `WyrmAssigned`

### Requirement: Analysis waits for the person

The system SHALL NOT analyse a project while one of the analyzer's questions for it is open, nor, with the lifecycle layer on, while a Draft or Ready feature has a proposed decision. An undecided feature holds a re-analysis too.

#### Scenario: Undecided feature

- **Given** a layer-on project whose Ready feature has one decision in state `Proposed`
- **When** a cycle runs
- **Then** no analysis starts and the project keeps its status

#### Scenario: Restart while a question is open

- **Given** an analyzer question is open and the server restarts
- **When** the first cycle runs
- **Then** the project is still held, since the question is read from the stored decisions

### Requirement: Re-analysis of a changed specification

The system SHALL re-analyse a `SpecificationModified` project that is `Running` with Wyvern enabled. With the lifecycle layer on it returns to `New` so that Wyrm runs first; with it off it goes to `WyrmAssigned` and is analysed at once.

#### Scenario: Layer on

- **Given** a layer-on project in status `SpecificationModified`
- **When** the Wyvern cycle picks it up
- **Then** its status becomes `New`, and Wyvern analyses it after Wyrm's next pre-analysis

#### Scenario: Layer off

- **Given** a layer-off project in status `SpecificationModified`
- **When** the Wyvern cycle picks it up
- **Then** Wyvern analyses it in the same pass, using the recommendation already on file

### Requirement: What Wyvern is given

The system SHALL give Wyvern the specification text, the Ready and Draft features, the tasks already in the project's task files with their status, Wyrm's recommendation when there is one, and the person's answers to earlier questions. A missing specification file fails the analysis.

#### Scenario: No recommendation on file

- **Given** a project without a readable `wyrm-recommendation.json`
- **When** Wyvern analyses it
- **Then** the analysis goes ahead without Wyrm's hints

### Requirement: Only decided work is planned

The system SHALL, with the lifecycle layer on, tell Wyvern to build only the approved and changed decisions of a feature that has a decision ledger and to leave its other decisions alone. A feature whose ledger has nothing to build is named as not to be built. A feature without a ledger, or any feature with the layer off, is planned whole.

#### Scenario: Deferred decision

- **Given** a feature with D1 approved and D2 deferred, on a layer-on project
- **When** Wyvern is asked for the breakdown
- **Then** D1 is listed to build and D2 is listed under "Do NOT build these" with its state and reason

### Requirement: Read-only look-ups during analysis

The system SHALL let Wyvern use up to 8 turns for a reply, with only `list_files`, `read_file` and `search_code` in the project's folder, and `project_decisions` when the project's decisions are available. It has no tool that writes files, runs commands or asks a person.

#### Scenario: Looking up an earlier decision

- **Given** a project with an answered question
- **When** Wyvern calls `project_decisions` during an analysis
- **Then** it gets the question with its answer, and any decision still open is marked open

### Requirement: Questions instead of a plan

The system SHALL let an analysis that may ask return questions for a person instead of tasks, at most 3, each needing a recommended answer that the question accepts and a one-line reason. A question failing the checks is dropped. While questions are put to a person nothing is planned and the previous analysis stands.

#### Scenario: Two open choices

- **Given** an analysis that may ask and a specification leaving two choices open
- **When** Wyvern returns two valid questions
- **Then** no task file is written and the earlier `analysis.json` is unchanged

#### Scenario: More than three questions

- **Given** a reply with five valid questions
- **When** it is read
- **Then** only the first three are asked

#### Scenario: Asking is not allowed

- **Given** an analysis that may not ask, because its earlier questions were answered
- **When** the reply still carries questions
- **Then** they are dropped and its tasks are used

### Requirement: Unusable analysis fails the project

The system SHALL set a project to `Failed` with "Analysis failed: …" when Wyvern's reply is empty, holds no JSON object, is still invalid after one repair request, or parses but has no tasks. A failed model call fails it too. The analysis is not retried until someone asks for it.

#### Scenario: Reply without tasks

- **Given** a `WyrmAssigned` project
- **When** Wyvern returns valid JSON whose areas hold no tasks
- **Then** the project is `Failed` with "Analysis failed: Wyvern analysis contained no tasks — the model reply was empty or not in the expected shape" and no task file is written

#### Scenario: Repaired reply

- **Given** a reply that breaks JSON with an unescaped quote
- **When** the one repair returns valid JSON
- **Then** the analysis goes on with the repaired content

### Requirement: A breakdown too large for one reply is made in parts

The system SHALL, when the breakdown is cut at the model's output limit, make the analysis in parts instead of asking for a repair: an outline without tasks, then one reply per area. Later analyses of that project start in parts until the server restarts or the project's Wyvern is replaced.

#### Scenario: First cut

- **Given** a large project whose one-reply breakdown stops at the output limit
- **When** Wyvern is asked again for an outline and then each area
- **Then** the parts are merged into one `analysis.json`

#### Scenario: Outline without areas

- **Given** an analysis in parts that is not asking questions
- **When** the outline names no areas
- **Then** the analysis fails

### Requirement: Merging parts

The system SHALL rename a task id already used by an earlier part to `<id>-2`, `<id>-3` and so on, with that part's own dependencies following the rename. Requirements of the outline that no task covers get one more reply asking for their tasks; any still uncovered are only logged.

#### Scenario: Same id in two areas

- **Given** area Backend wrote task `core-1`, and area Frontend also writes `core-1` and a task depending on it
- **When** the parts are merged
- **Then** Frontend's task is `core-1-2` and its dependent waits on `core-1-2`

### Requirement: An oversized area is written in batches

The system SHALL write an area whose own reply is cut in batches, asking for at most 8 tasks at a time and halving a cut batch down to 2. A batch of 2 still cut fails the analysis. The area ends when a batch says nothing is left, writes nothing, or writes only tasks already written, and after 25 batches at the latest.

#### Scenario: Batch cut once

- **Given** an area being written 8 tasks at a time
- **When** a batch is cut at the output limit
- **Then** the next request asks for at most 4 tasks, and the tasks already written are kept

#### Scenario: Batch limit reached

- **Given** an area that still reports tasks left after its 25th batch
- **When** that batch is merged
- **Then** the analysis goes on with the tasks written so far

### Requirement: Wyrm's limits always carry over

The system SHALL add every constraint and out-of-scope item of Wyrm's recommendation to the saved analysis when Wyvern's reply left it out, comparing the texts without regard to case.

#### Scenario: Wyvern drops a constraint

- **Given** a recommendation with the constraint "No CSS frameworks"
- **When** Wyvern's reply lists no constraints
- **Then** `analysis.json` lists "No CSS frameworks" under `constraints`

### Requirement: Dependency clean-up

The system SHALL remove from the analysis every dependency on an id that is neither a task of the analysis nor a task already in the project's task files, and SHALL break circular dependencies by removing the one that closes the circle.

#### Scenario: Unknown dependency

- **Given** task `ui-2` depends on `api-9`, which exists nowhere
- **When** the analysis is saved
- **Then** `ui-2` no longer depends on `api-9`

#### Scenario: Circular pair

- **Given** `a-1` depends on `a-2` and `a-2` depends on `a-1`
- **When** the analysis is saved
- **Then** only one of the two dependencies remains

### Requirement: Task files per area

The system SHALL write each area's tasks to `tasks/{area}-tasks.md`, the area name in lower case with spaces and characters such as `/`, `\`, `:` and `*` turned into dashes. Each task is `[id] name (depends on: …)` with its description, feature, specification version and hash, agent type and priority, and starts Unassigned. The tasks are also written to the task store when there is one.

#### Scenario: Area name with a slash

- **Given** an area named "Backend / API"
- **When** its tasks are written
- **Then** the file is `tasks/backend-api-tasks.md`

#### Scenario: Unknown priority

- **Given** a task whose priority is `medium`
- **When** it is written
- **Then** its priority is Normal; only `critical`, `high` and `low` give another one

#### Scenario: Task store failure

- **Given** the database refuses the area's task rows
- **When** the area's file was already saved
- **Then** the error is logged and the area counts as written

### Requirement: Areas that could not be written are tried again

The system SHALL keep a project `WyrmAssigned` with the failed areas recorded as pending when some area files could not be written, and on the next cycle SHALL process only those areas from the existing analysis, without a new breakdown.

#### Scenario: One area fails

- **Given** an analysis with areas Backend and Frontend, where writing Frontend fails
- **When** the next cycle runs
- **Then** only Frontend's tasks are written, and the project becomes `Analyzed` once none is pending

### Requirement: Re-analysis keeps existing tasks

The system SHALL leave tasks already in the task files as they are, and SHALL skip a newly analysed task whose id is already used in any area, or whose name equals that of a task already Done, ignoring case and punctuation. An area with nothing new gets no new file and is not left pending.

#### Scenario: Repeated finished task

- **Given** a Done task "Create README.md"
- **When** a re-analysis returns "Create README.md" again under a new id
- **Then** no second task is written

### Requirement: Saved analysis

The system SHALL save the latest accepted analysis as `analysis.json` in the project's folder, replacing the one before it, and SHALL load it again after a server restart. An unreadable file is treated as no analysis.

#### Scenario: Restart

- **Given** an analysed project
- **When** the server restarts and the project's Wyvern is created again
- **Then** its areas, tasks and constraints are available without a model call

#### Scenario: Re-analysis replaces the file

- **Given** a project with 20 tasks from its first analysis
- **When** a re-analysis returns 3 new tasks
- **Then** `analysis.json` lists the 3 new tasks, while the task files hold all 23

### Requirement: Features linked to their tasks

The system SHALL link a task to the feature named by its `featureId`, accepting the feature's exact id or its name in any case, and unlink it otherwise. A Ready or Draft feature that got a task becomes `AssignedToWyvern`; one that got none keeps its status and is offered to the next analysis.

#### Scenario: Feature left without a task

- **Given** two Ready features
- **When** the breakdown has tasks for only one of them
- **Then** that one is `AssignedToWyvern` and lists its task ids in `specification.features.json`, and the other stays Ready

### Requirement: Feature branches

The system SHALL create a git branch `feature/{first 8 characters of the feature id}-{name}` in the project's KoboldLair folder for each feature assigned to Wyvern, and record it on the feature. Without git, without a repository there, or when git refuses, the analysis goes on with no branch recorded.

#### Scenario: No repository

- **Given** a project folder that is not a git repository
- **When** a feature is assigned
- **Then** the feature is `AssignedToWyvern` with no branch and the analysis succeeds

### Requirement: Project structure in the analysis

The system SHALL record in the analysis the proposed naming conventions, folder purposes and file locations together with the files that already exist, read from the source folder of an imported project and otherwise from the project's KoboldLair folder. Files under `.git`, `node_modules`, `bin`, `obj`, `.vs`, `.vscode`, `dist`, `build`, `target`, `__pycache__`, `.next` and `.nuxt` are left out.

#### Scenario: Imported repository

- **Given** an imported project whose source folder has `src/app.py` and `node_modules/x.js`
- **When** it is analysed
- **Then** the existing files list `src/app.py` and not `node_modules/x.js`

### Requirement: Web file rules only for web projects

The system SHALL give Wyvern the web file rules (JavaScript in `js/` or `src/`, stylesheets in `css/`, only the main HTML page in the root) only when Wyrm's recommendation names a web language, stack or agent type: JavaScript, TypeScript, HTML, CSS, React, Angular, Vue or Svelte. Without a recommendation no web rules are given.

#### Scenario: .NET project

- **Given** a recommendation naming only C#, ASP.NET Core and `csharp`
- **When** Wyvern is asked for the breakdown
- **Then** its request has no `js/` or `css/` folder rule

### Requirement: Task agent types are always valid

The system SHALL turn a task's agent type into a registered one when writing the task: a registered type is kept in lower case, an alias becomes its type, a known area name is mapped, and anything else becomes `coding`.

#### Scenario: Area names and aliases

- **Given** tasks with agent types `frontend`, `ui`, `backend`, `docs` and `Rust`
- **When** their files are written
- **Then** they are `javascript`, `css`, `coding`, `documentation` and `coding`

### Requirement: One guide for choosing an agent type

The system SHALL give Wyrm's pre-analysis, Wyvern's breakdown and Wyvern's reassignment the same guide: every registered agent type with its purpose, and rules applied in order from the named technology down to `coding` as the last resort. A reassignment's list leaves out the types already tried.

#### Scenario: Reassignment after csharp

- **Given** a task that `csharp` escalated as the wrong agent type
- **When** Wyvern is asked for another type
- **Then** `csharp` is not among the listed types and is named as never to be chosen

### Requirement: Reassignment choice

The system SHALL accept Wyvern's choice of another agent type for a task only when it is a valid type or alias not tried before. A failed call, an unknown type or a tried one gives no choice, and the caller decides what happens then.

#### Scenario: Tried type named again

- **Given** `csharp` was already tried
- **When** Wyvern answers `csharp`
- **Then** the answer is refused and no choice is returned

### Requirement: Refinement proposals

The system SHALL have Wyvern propose one change for a task escalated as infeasible, too large or missing a dependency: split, add a dependency, revise, remove or no change. The proposal alone changes nothing. A failed call or an answer that cannot be applied comes back as no change with the reason.

#### Scenario: Valid split

- **Given** a task escalated as too large
- **When** Wyvern answers `split` with what remains, a reason and three sub-tasks, each with a title and a description
- **Then** the proposal is a split into those three, in that order

#### Scenario: Incomplete answer

- **Given** a `split` with one sub-task, a `split` with six, or any answer without a reason
- **When** it is read
- **Then** the proposal is no change, saying what was wrong; a split must have 2 to 5 sub-tasks

#### Scenario: Ambiguous dependency

- **Given** an `add_dependency` answer that names both an existing task and a new one, or neither
- **When** it is read
- **Then** the proposal is no change

### Requirement: Retrying a failed analysis from the chat

The system SHALL offer a `retry_analysis` tool with the actions `list` (failed projects, each error cut to 60 characters), `status` (a project's status and full error) and `retry`, which returns a `Failed` project to `New` for a fresh analysis.

#### Scenario: Retry

- **Given** a project in status `Failed`
- **When** the tool runs `retry` with its name
- **Then** the project is `New`, its error is cleared and the reply says the retry was initiated

#### Scenario: Project not failed

- **Given** a project in status `Analyzed`
- **When** the tool runs `retry` with its name
- **Then** nothing changes and the reply says the analysis could not be retried and why that can happen

### Requirement: Viewing an analysis from the chat

The system SHALL offer a read-only `view_analysis` tool with the actions `wyrm` (the recommendation), `wyvern` (areas, tasks, constraints, structure and requirements coverage) and `summary` (both in brief). `project` is required.

#### Scenario: Not analysed yet

- **Given** a project with a recommendation and no `analysis.json`
- **When** the tool runs `summary`
- **Then** Wyrm's part is shown and Wyvern's reads "Not yet available"

#### Scenario: Unknown project

- **Given** no project matching the given name or id
- **When** the tool runs
- **Then** it answers `Error: Project '<name>' not found.`

### Requirement: Stuck project warnings

The system SHALL log a warning on each Wyvern cycle for every `Running` project that has been `WyrmAssigned` or `AwaitingVerification` for more than 2 hours since its last update. The project itself is not changed.

#### Scenario: Waiting since the morning

- **Given** a `Running` project in `WyrmAssigned`, last updated 3 hours ago
- **When** a Wyvern cycle runs
- **Then** a warning names the project, its status and how long it has been there

### Requirement: Web client command socket

The system SHALL answer `ping` on the `/wyvern` WebSocket with `{ "type": "pong" }` and pass any other named command to the web client's command handler. A message it cannot process gets `{ "type": "error", "error": … }`, and one over the size limit closes the connection.

#### Scenario: Message without a command

- **Given** an open `/wyvern` connection
- **When** the client sends JSON with neither `action` nor `command`
- **Then** it gets an error starting "Unknown action:" and the connection stays open
