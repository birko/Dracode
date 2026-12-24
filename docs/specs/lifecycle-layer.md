---
area: lifecycle-layer
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair/Agents/Tools/LifecycleLayerTool.cs
  - DraCode.KoboldLair/Services/ProjectChangelog.cs
  - DraCode.KoboldLair/Services/ProjectConventions.cs
  - DraCode.KoboldLair/Services/ProjectLayer.cs
  - DraCode.KoboldLair/Services/ProjectPlanRenderer.cs
shaped-by: [FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Lifecycle layer

## Purpose

The lifecycle layer keeps a project's working documents beside its code: a README, an agent guide, a changelog, a features folder, a rendered plan, and the lasting conventions Wyrm draws from the specification. Each project has its own switch for it. People read these files, agents take rules from the conventions, and the task, analysis and merge parts of KoboldLair trigger the updates. The files are written from KoboldLair's records; edits to the rendered ones are not read back.

## Requirements

### Requirement: Default state of the layer

The system SHALL register a new project with the layer on and lifecycle commits on, unless the creator turned the layer off, and SHALL register an imported project with both off.

#### Scenario: Project created over REST

- **Given** no `lifecycleEnabled` in the request
- **When** `POST /api/v1/projects` creates the project
- **Then** the project has the layer on and commits on, and the layer's files are added at once

#### Scenario: Creator declines

- **Given** a request with `lifecycleEnabled: false`
- **When** the project is created
- **Then** the layer is off and no layer file is written, while the commit setting is still on

#### Scenario: Imported repository

- **Given** an existing codebase
- **When** it is registered as an existing project
- **Then** the layer and the commit setting are both off

### Requirement: Switching from the chat

The system SHALL offer the `lifecycle_layer` tool with the actions `status`, `on`, `off`, `commits_on` and `commits_off` for a project given by name or id.

#### Scenario: Reading the state

- **Given** a project with the layer on and commits off
- **When** the tool is called with `status`
- **Then** it answers that the layer is on and that the lifecycle files are left for the person to commit

#### Scenario: Unknown action

- **Given** a project the caller can see
- **When** the tool is called with the action `enable`
- **Then** it answers "Error: action must be status, on, off, commits_on or commits_off" and changes nothing

#### Scenario: Missing project

- **Given** a call with no project
- **When** the tool runs
- **Then** it answers "Error: project is required"

### Requirement: Only the caller's projects from the chat

The system SHALL answer the `lifecycle_layer` tool with "not found" for a project the caller cannot see, the same as for one that does not exist.

#### Scenario: Another person's project

- **Given** a project named `shop` that is not among the caller's visible projects
- **When** the tool is called with `off` for `shop`
- **Then** it answers "Project 'shop' not found." and the layer stays as it was

### Requirement: Switching over REST

The system SHALL accept `PATCH /api/v1/projects/{id}/lifecycle` with `enabled`, `commit` or both, and return the resulting `lifecycleEnabled` and `lifecycleCommits`.

#### Scenario: Only the commit setting

- **Given** the caller's own project with the layer on
- **When** the body is `{ "commit": false }`
- **Then** the answer is 200 with `lifecycleEnabled: true` and `lifecycleCommits: false`

#### Scenario: Empty change

- **Given** a body with neither value
- **When** the request is made
- **Then** the answer is 400 "enabled or commit is required"

#### Scenario: Project of someone else

- **Given** a project the caller may not access
- **When** the request is made
- **Then** the answer is 404

### Requirement: Switching on takes effect at once

The system SHALL render the plan and add the layer's files as soon as the layer is switched on, without waiting for the next task change.

#### Scenario: Project with tasks

- **Given** a project with task files and the layer off
- **When** the layer is switched on
- **Then** its `tasks/` folder holds the rendered plan and its repository root holds the layer's files

### Requirement: Switching off keeps the files

The system SHALL stop updating the plan, the layer's files, the changelog and the records while the layer is off, and SHALL leave what was already written in place.

#### Scenario: Layer switched off

- **Given** a project with a rendered plan and a features folder
- **When** the layer is switched off and a task then finishes
- **Then** the files are still there and show the state from before the switch

### Requirement: Root files seeded once

The system SHALL write `README.md`, `AGENTS.md` and `CHANGELOG.md` at the repository root only when each is missing, and SHALL leave an existing `README.md` or `CHANGELOG.md` unchanged on a refresh.

#### Scenario: Repository with its own README

- **Given** a repository that has `README.md` but no `AGENTS.md` or `CHANGELOG.md`
- **When** the layer is refreshed
- **Then** `AGENTS.md` and `CHANGELOG.md` are added and `README.md` is unchanged

#### Scenario: Seeded changelog

- **Given** a repository with no `CHANGELOG.md`
- **When** the layer is refreshed
- **Then** the new file has a `# Changelog` title, a Keep a Changelog link and an empty `## [Unreleased]` section

### Requirement: README opening from the specification

The system SHALL open a seeded README with the project's name and the first specification paragraph that starts with neither `#` nor `-`.

#### Scenario: Specification with a title

- **Given** a specification with a title, a blank line, then "A shop for books."
- **When** the README is seeded
- **Then** it reads the project's name as the title, then "A shop for books.", then where the plan and features are

#### Scenario: No specification yet

- **Given** a project without specification text
- **When** the README is seeded
- **Then** it has the title and the sentence about KoboldLair, with no opening paragraph

### Requirement: Where the layer lives

The system SHALL write the layer to the source folder of an imported project and to the project's own folder otherwise, and SHALL name `tasks/` as the plan's location only when the plan is in that same folder.

#### Scenario: Imported project

- **Given** an imported project whose source folder exists
- **When** its layer is switched on
- **Then** the files are in the source folder, and its README and guide say KoboldLair keeps the plan, giving no local path

#### Scenario: Project KoboldLair created

- **Given** a project whose repository is its KoboldLair folder
- **When** its layer is written
- **Then** the README says its plan is in `tasks/`

### Requirement: Conventions block in the agent guide

The system SHALL rewrite only the part of `AGENTS.md` between `<!-- koboldlair:conventions -->` and `<!-- /koboldlair:conventions -->` with the active records, under Rules, Vocabulary and Hard-to-reverse choices.

#### Scenario: A new convention

- **Given** a guide with the markers and the person's own text below them
- **When** Wyrm records `CONV-3` and the layer is refreshed
- **Then** the block lists `CONV-3` and the person's text is unchanged

#### Scenario: Guide without markers

- **Given** an existing `AGENTS.md` with no markers
- **When** the layer is refreshed
- **Then** the file is left as it is

### Requirement: Features folder from the specification

The system SHALL render `docs/features/` with a `README.md` index and one `FEATURE-NNN-<name>/idea.md` per specification feature, carrying its status, priority, description, acceptance criteria and user stories.

#### Scenario: First feature

- **Given** a specification with one Ready feature "Login & Sign-up"
- **When** the layer is refreshed
- **Then** `docs/features/FEATURE-001-login-sign-up/idea.md` exists with `status: ready`, and the index links to it

#### Scenario: No features

- **Given** a specification without features
- **When** the layer is refreshed
- **Then** the index has the row "No features yet"

### Requirement: A repository's own features folder

The system SHALL write nothing in `docs/features/` when that folder already exists without the `.koboldlair` marker file.

#### Scenario: Team with its own feature documents

- **Given** an imported repository with a `docs/features/` folder and no `.koboldlair` in it
- **When** the layer is refreshed
- **Then** that folder is unchanged and the root files are still seeded

### Requirement: Stable feature numbers

The system SHALL keep each feature's folder name in `docs/features/.koboldlair` from its first rendering, and give a new feature the highest recorded number plus one.

#### Scenario: Renamed feature

- **Given** a feature rendered as `FEATURE-002-search`
- **When** it is renamed to "Find books" and the layer is refreshed
- **Then** its folder is still `FEATURE-002-search` and its page shows the new name

#### Scenario: Removed feature's number

- **Given** features 001 and 002, and 002 is removed from the specification
- **When** another feature is added
- **Then** it becomes `FEATURE-003`

### Requirement: Removed features leave the folder

The system SHALL delete every `FEATURE-*` folder in a features folder it renders that belongs to no current feature, together with all its files.

#### Scenario: Feature deleted

- **Given** a rendered `FEATURE-002-search` folder
- **When** the feature is no longer in the specification and the layer is refreshed
- **Then** the folder is gone and the index no longer lists it

### Requirement: Decision page of a feature

The system SHALL render `decisions.md` beside `idea.md` for a feature that has decisions, with each decision's text, state and reason, then the history of changes in date order.

#### Scenario: Proposed decision

- **Given** a feature with a proposed decision that carries a recommendation
- **When** the layer is refreshed
- **Then** its row reads `proposed` with "recommended: " and the recommendation as the reason

#### Scenario: Feature without decisions

- **Given** a feature with no decisions
- **When** the layer is refreshed
- **Then** no `decisions.md` is written for it

### Requirement: Unchanged layer files are not rewritten

The system SHALL write a root or features file only when its content differs, and SHALL make no commit when a refresh changed nothing.

#### Scenario: Refresh with no change

- **Given** a project whose layer is up to date
- **When** the layer is refreshed
- **Then** no file is written and no commit is made

### Requirement: Committing the layer's files

The system SHALL stage the layer files a refresh wrote or removed and commit them with the message "docs: the lifecycle layer, by KoboldLair" when lifecycle commits are on and the root is a git repository.

#### Scenario: Commits on

- **Given** a created project with commits on
- **When** a refresh changes `docs/features/README.md`
- **Then** a commit authored by KoboldLair contains that file

#### Scenario: Commits off

- **Given** a project with commits off
- **When** a refresh changes files
- **Then** the files are changed on disk and no commit is made

### Requirement: Layer failures do not stop the work

The system SHALL log a failure to refresh the layer or to record a merge in the changelog, and let the change that triggered it stand.

#### Scenario: File that cannot be written

- **Given** a `docs/features/README.md` that another program holds locked
- **When** a specification change triggers a refresh
- **Then** a warning is logged and the specification change is kept

### Requirement: Plan rendered as epic, stories and tasks

The system SHALL render the plan in the project's `tasks/` folder as `EPIC-001-<project>/EPIC.md`, one `STORY-NNN-<name>/STORY.md` per feature, and one `TASK-NNN-<title>.md` per task in its feature's story.

#### Scenario: Feature with two tasks

- **Given** a project "Shop" with one feature "Search" and two tasks for it
- **When** the plan is rendered
- **Then** `tasks/EPIC-001-shop/STORY-001-search/` holds `STORY.md` and two task files

#### Scenario: Project not analysed

- **Given** a project with no task files yet
- **When** a rendering is asked for
- **Then** no plan is written

### Requirement: Tasks without a feature

The system SHALL put tasks linked to no feature, or to one no longer in the specification, in a story named "Other work", rendered only when there are such tasks.

#### Scenario: Setup task

- **Given** a task with no feature
- **When** the plan is rendered
- **Then** its file is in the "Other work" story

### Requirement: Stable plan numbers

The system SHALL keep the epic's, stories' and tasks' names in `tasks/.plan-ids.json` from their first rendering, and give new ones the highest recorded number plus one.

#### Scenario: Task text rewritten

- **Given** a task rendered as `TASK-004-add-login`
- **When** its text changes and the plan is rendered again
- **Then** its file name is unchanged and its heading shows the new title

#### Scenario: Unreadable numbers file

- **Given** a `.plan-ids.json` that is not valid JSON
- **When** the plan is rendered
- **Then** numbering starts again from 001

### Requirement: Content of a task file

The system SHALL show in each task file its state, priority, area, dependencies, context, acceptance criteria and human test plan, and its tag and agent when it has them.

#### Scenario: Dependency on a known task

- **Given** a task that depends on `api-1`, which is rendered as `TASK-003`
- **When** the plan is rendered
- **Then** its file has `depends-on: [TASK-003]`

#### Scenario: Task with no recorded criteria

- **Given** a task with no "Acceptance criteria:" text and no test steps in the analysis
- **When** the plan is rendered
- **Then** the sections read "Not recorded." and "Not written yet."

#### Scenario: Failed task

- **Given** a failed task with an error message
- **When** the plan is rendered
- **Then** its file ends with a Notes section carrying that message

### Requirement: Task text from the analysis

The system SHALL take a task's context, criteria and test steps from the task with the same tag in the project's `analysis.json`, and use the tracked task text when there is no such entry or the analysis cannot be read.

#### Scenario: Analysis present

- **Given** a task `[api-1] Add login` whose analysis entry has a full description and two test steps
- **When** the plan is rendered
- **Then** the file's context is the full description, and the test plan has two unchecked boxes

#### Scenario: Broken analysis file

- **Given** an `analysis.json` that is not valid JSON
- **When** the plan is rendered
- **Then** the task files are written from the tracked text

### Requirement: Blocked shown beside the state

The system SHALL mark a task blocked, with the reason, in its file and on the dashboard when a dependency failed, a dependency was cancelled, or it waits on a person's answer.

#### Scenario: Cancelled dependency

- **Given** an unassigned task depending on the cancelled task `api-1`
- **When** the plan is rendered
- **Then** its state is `to do` and its blocked reason is "waits on cancelled task api-1"

#### Scenario: Waiting on the person

- **Given** a task waiting on an answer to a question
- **When** the plan is rendered
- **Then** its state is `in progress` and its blocked reason is "waiting on your answer"

### Requirement: State of stories and the epic

The system SHALL show a story or the epic as `done` when it has tasks and all are done or cancelled, `planned` when all are unassigned or there are none, and `in progress` otherwise.

#### Scenario: Last open task cancelled

- **Given** a story with one done and one cancelled task
- **When** the plan is rendered
- **Then** the story is `done`

#### Scenario: Only a failed task

- **Given** a story whose one task failed
- **When** the plan is rendered
- **Then** the story is `in progress`

### Requirement: Plan dashboard

The system SHALL write `tasks/README.md` with the project's overall state, how many tasks are done out of all, and one table per story listing each task's state and priority.

#### Scenario: Partly built project

- **Given** a project with 3 done tasks out of 5
- **When** the plan is rendered
- **Then** the dashboard says "3 of 5 tasks done." and has one table per story

### Requirement: The rendered plan is one-way

The system SHALL overwrite the plan files on every rendering and delete any file in the epic's folder that the rendering did not write.

#### Scenario: Hand edit

- **Given** a person edits a task file and adds `notes.txt` to a story folder
- **When** the plan is rendered again
- **Then** the edit is overwritten and `notes.txt` is gone

### Requirement: When the plan follows a change

The system SHALL render the plan after each save of an area's tasks and after a change made to a task file directly, one rendering of a project at a time, and refresh the layer after it.

#### Scenario: Task finishes

- **Given** a project with the layer on
- **When** a task is saved as done
- **Then** its file, story, epic and dashboard show the new state

#### Scenario: Rendering fails

- **Given** a plan folder that cannot be written
- **When** tasks are saved
- **Then** the save stands and a warning is logged

### Requirement: Lasting project records

The system SHALL keep the conventions, terms and hard-to-reverse choices Wyrm returns in `project-conventions.json` in the project's folder, with ids `CONV-n`, `TERM-n` and `DEC-n`, and render them for people in `conventions.md`.

#### Scenario: First analysis

- **Given** a project with the layer on and no records
- **When** Wyrm returns two conventions and one term
- **Then** they are saved as `CONV-1`, `CONV-2` and `TERM-1`, and `conventions.md` lists each with its quoted source

#### Scenario: Layer off

- **Given** a project with the layer off
- **When** Wyrm analyses it
- **Then** no records are saved

#### Scenario: Project reset

- **Given** a project KoboldLair created, with records
- **When** the project is reset
- **Then** both files are kept

### Requirement: Records must quote the specification

The system SHALL drop a returned record that has no text, an unknown kind, or a source not found in the specification, comparing without regard to case, spacing, curly quotes or a leading list mark.

#### Scenario: Invented rule

- **Given** a returned convention whose source is not in the specification
- **When** the records are merged
- **Then** it is not recorded

#### Scenario: Quoted list line

- **Given** a source "- Use  UTC everywhere" and the specification line "use UTC everywhere"
- **When** the records are merged
- **Then** the record is accepted and its source is saved without the dash

### Requirement: Records keep their ids

The system SHALL update an existing record when a returned one has its id, or has its kind and the same text, and SHALL leave a record that the analysis did not mention as it was.

#### Scenario: Reworded convention

- **Given** the record `CONV-1`
- **When** Wyrm returns `CONV-1` with new text and a source the specification holds
- **Then** `CONV-1` has the new text and no new record is added

#### Scenario: Record left out

- **Given** the active records `CONV-1` and `CONV-2`
- **When** Wyrm returns only `CONV-1`
- **Then** `CONV-2` is still active

### Requirement: Retiring a record

The system SHALL retire a record only when a reason is given, keep it with its date and reason, and make it active again when a later analysis returns it.

#### Scenario: Specification dropped a rule

- **Given** the active record `DEC-1`
- **When** Wyrm retires it with a reason
- **Then** `conventions.md` lists it under Retired with the reason and date, and the agent guide no longer shows it

#### Scenario: No reason

- **Given** the active record `DEC-1`
- **When** Wyrm retires it with an empty reason
- **Then** it stays active

### Requirement: Records enforced only while the specification says so

The system SHALL hold finished tasks only to active conventions and choices whose quoted source is still in the specification or its features' names and descriptions; terms are not rules.

#### Scenario: Line removed from the specification

- **Given** the active record `CONV-1` whose source line was deleted from the specification
- **When** a finished task is checked against the conventions
- **Then** `CONV-1` is not among the rules, although it is still listed as active

### Requirement: Changed specification refreshes the records

The system SHALL send a project with the layer on back to status New when its changed specification is to be re-analysed, so that Wyrm updates the records first.

#### Scenario: Layer on

- **Given** an analysed project with the layer on and a changed specification
- **When** the re-analysis is due
- **Then** the project becomes New, and Wyrm is given the current active records with their ids

#### Scenario: Layer off

- **Given** the same project with the layer off
- **When** the re-analysis is due
- **Then** it is analysed again without going back to Wyrm

### Requirement: Merged features recorded in the changelog

The system SHALL record a feature in the root `CHANGELOG.md` when its branch is merged through KoboldLair, under `## [Unreleased]` and `### Added`, with a summary and what was built. What was built is its approved and changed decisions, or its done tasks when it has no decisions.

#### Scenario: Feature with decisions

- **Given** a finished feature "Search" with one approved and one deferred decision
- **When** its branch is merged
- **Then** the changelog has a "**Search**" entry listing only the approved decision

#### Scenario: Branch of no feature

- **Given** a branch that belongs to no feature
- **When** it is merged
- **Then** the changelog is unchanged

### Requirement: Changelog only on the base branch

The system SHALL not write the changelog entry while the repository is on a branch other than `main`; the merge itself stands.

#### Scenario: Another branch checked out

- **Given** a repository that is on `develop` after the merge
- **When** the merge is to be recorded
- **Then** `CHANGELOG.md` is unchanged and a warning is logged

### Requirement: Partly built feature

The system SHALL mark a feature merged while any of its tasks is neither done nor cancelled as "(in part)" and list only its done tasks, even when it has decisions.

#### Scenario: One task open

- **Given** a feature with two done tasks and one still running
- **When** its branch is merged
- **Then** its entry is marked "(in part)" and lists the two done tasks

### Requirement: One entry per unreleased feature

The system SHALL rewrite a feature's entry in place when it is already under `## [Unreleased]`, and leave released sections alone.

#### Scenario: Later merge completes the feature

- **Given** an unreleased "(in part)" entry for "Search"
- **When** the rest of the feature is merged
- **Then** the same entry loses "(in part)" and says what is built now

#### Scenario: Entry already right

- **Given** an entry that would not change
- **When** the branch is merged again
- **Then** the file is not written and the merge reports no changelog change

### Requirement: Fixes listed separately

The system SHALL list each done fix task of the merged feature's tasks under `### Fixed` as the feature's name and what was fixed, once per unreleased section.

#### Scenario: Feature with a fix

- **Given** a feature "Search" with a done fix task for one of its tasks
- **When** its branch is merged twice
- **Then** `### Fixed` has one line for it, starting "- Search: "

### Requirement: Short feature summaries

The system SHALL summarise a feature in the changelog by the first sentence of its description's first line, shortened when it is over 120 characters.

#### Scenario: Long sentence

- **Given** a description whose first sentence has 200 characters with no colon, semicolon or spaced dash
- **When** the feature is recorded
- **Then** the summary is cut at a word within 120 characters and ends with "…"

### Requirement: Committing the changelog

The system SHALL stage and commit a recorded merge's `CHANGELOG.md` change as "docs: changelog for" and the feature's name when lifecycle commits are on, and otherwise leave the change uncommitted.

#### Scenario: Commits off

- **Given** a project with the layer on and commits off
- **When** a feature is merged
- **Then** `CHANGELOG.md` has the entry and no changelog commit is made
