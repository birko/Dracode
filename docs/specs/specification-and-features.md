---
area: specification-and-features
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair/Agents/Tools/DeleteFeatureTool.cs
  - DraCode.KoboldLair/Agents/Tools/FeatureManagementTool.cs
  - DraCode.KoboldLair/Agents/Tools/ProcessFeaturesTool.cs
  - DraCode.KoboldLair/Agents/Tools/SpecificationHistoryTool.cs
  - DraCode.KoboldLair/Agents/Tools/SpecificationManagementTool.cs
  - DraCode.KoboldLair/Events/Specification/SpecificationEvents.cs
  - DraCode.KoboldLair/Models/Projects/Specification.cs
  - DraCode.KoboldLair/Models/Tasks/Feature.cs
  - DraCode.KoboldLair/Models/Tasks/FeatureLedger.cs
  - DraCode.KoboldLair/Models/Tasks/FeatureStatus.cs
  - DraCode.KoboldLair/Services/EventSourcing/SpecificationEventService.cs
  - DraCode.KoboldLair/Services/SpecificationService.cs
  - DraCode.KoboldLair/Validation/FeatureValidator.cs
  - DraCode.KoboldLair/Validation/SpecificationValidator.cs
shaped-by: [FEATURE-018, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Specifications and features

## Purpose

This capability keeps what a project is meant to be: the specification text, its version, its list of features, the decisions taken about each feature, and a history of every recorded change. Dragon's specification keeper (Sage) edits it through chat tools, the REST API edits it for the web client, and the pre-analysis, the analysis, the question chain and the checkers read it to know what to build and what not to build.

## Requirements

### Requirement: A specification is two files in its project folder

The system SHALL keep a specification as `specification.md` (the text) and `specification.features.json` (the sidecar) in one project folder. The sidecar holds `specificationVersion`, `specificationContentHash`, `features`, and, once known, `specificationId` and `lifecycleLayer`.

#### Scenario: State survives a restart

- **Given** a specification at version 4 with two features, saved before the server stopped
- **When** it is loaded by name after a restart
- **Then** its text comes from `specification.md`, and its version 4, hash, id and both features come from `specification.features.json`

### Requirement: The folder name is derived from the specification name

The system SHALL find a specification loaded by name in the projects path under a folder name made from that name: characters invalid in a file name become one `_` between the parts they separate and are dropped at the ends, outer spaces are trimmed, spaces become `-`, and the result is lowercased. The projects path defaults to `./projects`.

#### Scenario: A name with spaces

- **Given** a projects path of `./projects`
- **When** the specification `My Todo App` is loaded by name
- **Then** it is read from `./projects/my-todo-app/specification.md`

### Requirement: Creating needs the person's lifecycle answer

The system SHALL refuse `manage_specification` with action `create` when `lifecycle_layer` is missing or is not a true/false value, and SHALL write nothing.

#### Scenario: No answer given

- **Given** a request to create a specification with a name and content
- **When** `lifecycle_layer` is left out
- **Then** the reply is an error starting "lifecycle_layer is required for create" that says to ask the user, and no file is written

#### Scenario: Name or content missing

- **Given** a `create` request without `content`
- **When** the tool runs
- **Then** the reply is "Error: name and content are required for create action"

### Requirement: The lifecycle answer is stored with the specification

The system SHALL save the lifecycle answer given at creation in the sidecar as `lifecycleLayer`, so that it can be read when the project is registered. An answer never given reads as unknown, not as no.

#### Scenario: The person said no

- **Given** a `create` with `lifecycle_layer` false
- **When** the sidecar is read afterwards
- **Then** it holds `lifecycleLayer: false`

#### Scenario: Never asked

- **Given** a sidecar without `lifecycleLayer`
- **When** the choice is read
- **Then** the result is empty, neither true nor false

### Requirement: Creating never replaces an existing specification

The system SHALL refuse `manage_specification` `create` when `specification.md` already exists in the folder resolved for the name.

#### Scenario: The file is already there

- **Given** a project folder that holds `specification.md`
- **When** `create` is called for that name
- **Then** the reply says the specification "already exists. Use 'update' action instead." and the file is unchanged

### Requirement: Specification content is not checked in chat

The system SHALL accept any name and text that `manage_specification` is given for `create` and `update` in a Dragon session. The rules that exist for a specification (name required and at most 200 characters, content at least 10 characters) are not applied, because the session's tool is built without them.

#### Scenario: A very short text

- **Given** a Dragon session
- **When** a specification is created with the content `todo` and a lifecycle answer
- **Then** it is created, with no validation error

### Requirement: Listing specifications

The system SHALL list, for `manage_specification` `list`, the names of all folders directly under the projects path that hold a `specification.md`, whoever owns them.

#### Scenario: Some folders have no specification

- **Given** the folders `alpha` (with `specification.md`) and `beta` (without)
- **When** `list` is called
- **Then** only `alpha` is listed

#### Scenario: Nothing to list

- **Given** a projects path that does not exist or holds no specification
- **When** `list` is called
- **Then** the reply is "No specifications found."

### Requirement: Loading a specification into the session

The system SHALL return, for `manage_specification` `load`, the text now on disk and the number of features, and keep the specification for the session's later feature actions. When the host supplies a project summary, it is added to the reply.

#### Scenario: Loaded by name

- **Given** a specification `shop` with 3 features on disk
- **When** `load` is called with the name `shop`
- **Then** the reply holds the full text and "Features: 3"

#### Scenario: Unknown name

- **Given** no `specification.md` for the name `ghost`
- **When** `load` is called for it
- **Then** the reply is "Error: Specification 'ghost' not found"

### Requirement: Updating in chat saves a new version

The system SHALL, on `manage_specification` `update`, write the new text, raise the version by one from the version on disk, store the new content hash, and keep the features on disk. An `update` for a specification that does not exist is refused.

#### Scenario: A feature was added meanwhile

- **Given** a session holding version 2 with one feature, and a second feature since added over REST
- **When** the session updates the text
- **Then** the specification is version 3 and both features are kept

#### Scenario: Nothing to update

- **Given** no specification named `ghost`
- **When** `update` is called for it
- **Then** the reply says it "does not exist. Use 'create' action instead."

### Requirement: An outdated copy does not overwrite newer text

The system SHALL refuse a chat `update` when the text on disk is not exactly the text the session holds for that name. The session's copy is then read again and the reply carries the current text. A session holding no text for the name is not checked and overwrites.

#### Scenario: The file changed since it was loaded

- **Given** a session that loaded the text, and a REST edit made afterwards
- **When** the session calls `update`
- **Then** nothing is written, and the reply says the specification "changed since you loaded it", names its version and includes its current text

#### Scenario: The change is made again

- **Given** a session whose update was just refused this way
- **When** it calls `update` again with no further outside change
- **Then** the update is saved

### Requirement: A changed specification asks for a new analysis

The system SHALL report the specification's file path to the project registry after a chat `update`. The registry then marks the project `SpecificationModified` if it is `Analyzed`, `InProgress` or `Completed`, and leaves any other project as it is.

#### Scenario: An analysed project

- **Given** a project with status `Analyzed`
- **When** its specification is updated in chat
- **Then** its status becomes `SpecificationModified`

#### Scenario: A project not analysed yet

- **Given** a project with status `Prototype`
- **When** its specification is updated in chat
- **Then** its status stays `Prototype`

### Requirement: Saving text by project name

The system SHALL let the REST API save a specification's text without loading it first, creating the project folder if needed. A first save gives version 1; each later save raises the version by one, even when the text is the same. No check is made that the caller saw the latest text.

#### Scenario: First save

- **Given** a project name with no specification
- **When** text is saved for it
- **Then** the files are created with version 1 and the text's hash

#### Scenario: Same text saved again

- **Given** a specification at version 1
- **When** the same text is saved again
- **Then** the version is 2 and the hash is unchanged

### Requirement: The content hash identifies the text

The system SHALL compute a specification's content hash as the SHA-256 of its UTF-8 text, written as 64 lowercase hex characters, at every version increase and at a first save by name. A specification created in chat keeps an empty hash until its first change.

#### Scenario: After an update

- **Given** any specification
- **When** its text is updated
- **Then** `specificationContentHash` in the sidecar equals the SHA-256 of the new text in lowercase hex

#### Scenario: Just created in chat

- **Given** a specification just created with `manage_specification`
- **When** its sidecar is read
- **Then** `specificationVersion` is 1 and `specificationContentHash` is empty

### Requirement: Edits of one project run one at a time

The system SHALL run read-change-save edits of one project folder one after another within a server process, across chat sessions and REST requests. Edits of different projects do not wait for each other. Creating in chat and plain reads do not take a turn.

#### Scenario: Two features added at once

- **Given** a specification with no features
- **When** two REST requests each add a feature at the same moment
- **Then** both features are in the sidecar afterwards

### Requirement: Feature actions work on the current files

The system SHALL read the text and the sidecar from disk again before each `manage_feature`, `delete_feature` and `process_features` action, and apply the action to what it read.

#### Scenario: A feature removed elsewhere

- **Given** a session that loaded a specification with the feature `Login`, since removed over REST
- **When** the session calls `manage_feature` `update` for `Login`
- **Then** the reply says the feature is not found, and it is not brought back

### Requirement: Feature tools need a loaded specification

The system SHALL refuse `manage_feature`, `delete_feature` and `process_features` for a specification the session has neither loaded nor created. The name must match the name it was loaded under, including letter case.

#### Scenario: Not loaded yet

- **Given** a session that has loaded nothing
- **When** `manage_feature` `list` is called for `shop`
- **Then** the reply is "Error: Specification 'shop' not found. Load or create it first."

### Requirement: Older sidecars still load

The system SHALL read a sidecar that is a bare list of features. The specification then has version 1, and the next save writes the current format.

#### Scenario: A bare list

- **Given** a `specification.features.json` that is a JSON array of two features
- **When** the specification is loaded by name
- **Then** both features are present and the version is 1

### Requirement: An unreadable sidecar reads as no features

The system SHALL load a specification whose sidecar is missing or cannot be parsed without an error or warning, with its text and no features. On a load by name the sidecar is then written again with a new id, version 1 and no features, replacing the unreadable file.

#### Scenario: A damaged file

- **Given** a `specification.features.json` cut off in the middle
- **When** the specification is loaded by name
- **Then** the load succeeds with no features, and the file on disk now holds an empty feature list

### Requirement: A specification has one lasting id

The system SHALL give each specification an id that is saved in the sidecar as `specificationId` and stays the same on every later load and save. The id is settled at creation or on the first load that finds none, and copied to the project's record; a failure to copy it is ignored.

#### Scenario: An older specification without an id

- **Given** a sidecar with no `specificationId`
- **When** the specification is loaded by name twice
- **Then** the first load saves a new id and the second returns the same one

### Requirement: Earlier history is gathered under the lasting id

The system SHALL, when it settles a new id, copy history recorded under older ids to it, oldest first. It takes histories that created a specification of the same name (ignoring case), and those linked to them, or to the current text and features, by content hash or feature id. The old records stay. If gathering fails, the specification starts a new history.

#### Scenario: History under two older ids

- **Given** a creation recorded under one old id and an update of the same text recorded under another
- **When** the specification is first loaded without a saved id
- **Then** its history shows both events in time order under the new id

#### Scenario: The event store cannot be read

- **Given** an event store that fails while history is gathered
- **When** the specification is loaded
- **Then** the load succeeds with a new id and no earlier events

### Requirement: A person's definition is written into the text

The system SHALL append an answer that defines something as the line `- <question> — <answer>` at the end of the `## Definitions` section, adding that section at the end of the text when there is none. Line breaks in the question and answer become spaces. The change is saved as a new version. With no specification, nothing happens.

#### Scenario: First definition

- **Given** a specification at version 2 without a `## Definitions` heading
- **When** the answer "30 days" to "How long is a trial?" is recorded
- **Then** the text ends with a `## Definitions` section holding `- How long is a trial? — 30 days`, and the version is 3

#### Scenario: A section follows the definitions

- **Given** a text where `## Definitions` is followed by `## Out of scope`
- **When** a definition is recorded
- **Then** its line is the last one of the `## Definitions` section, before `## Out of scope`

### Requirement: New features start as Draft

The system SHALL create a feature with `manage_feature` `create` in status Draft, with its own id. `feature_name` and `description` are required; `priority` is `medium` when not given, and is stored as written. A name already used is not refused.

#### Scenario: No priority given

- **Given** a loaded specification
- **When** the feature `Login` is created with a description only
- **Then** it is saved with status Draft and priority `medium`, and the reply gives its id

#### Scenario: No description

- **Given** a loaded specification
- **When** `create` is called with only `feature_name`
- **Then** the reply is "Error: feature_name and description are required for create action"

### Requirement: Only Draft features can be updated

The system SHALL change a feature's description or priority with `manage_feature` `update` only while its status is Draft. The feature is found by name, ignoring case; with two of the same name, the first one is used.

#### Scenario: A Draft feature

- **Given** the Draft feature `Login`
- **When** `update` is called for `login` with priority `high`
- **Then** its priority is `high` and its description is unchanged

#### Scenario: A Ready feature

- **Given** the feature `Login` with status Ready
- **When** `update` is called for it
- **Then** the reply says it cannot be updated and names its status, and nothing changes

### Requirement: Deleting a feature in chat

The system SHALL remove a feature with `delete_feature` only when `confirm` is `yes` and the feature's status is Draft.

#### Scenario: Not confirmed

- **Given** the Draft feature `Login`
- **When** `delete_feature` is called without `confirm`
- **Then** the reply is "Error: confirmation required. Set confirm to 'yes' to delete." and the feature stays

#### Scenario: Already in progress

- **Given** the feature `Login` with status InProgress
- **When** `delete_feature` is called with `confirm` set to `yes`
- **Then** the reply says it cannot be deleted because of its status, and the feature stays

### Requirement: Promoting Draft features to Ready

The system SHALL set each Draft feature named in the comma-separated `feature_names` of `process_features` `promote` to Ready. Names not found and features that are not Draft are reported and do not stop the others.

#### Scenario: A mixed list

- **Given** `Login` in Draft, `Search` in Completed and no feature `Chat`
- **When** `promote` is called with `Login, Search, Chat`
- **Then** `Login` becomes Ready, and the reply lists `Search` as not draft and `Chat` as not found

#### Scenario: No names

- **Given** a loaded specification
- **When** `promote` is called without `feature_names`
- **Then** the reply is an error saying `feature_names` is required

### Requirement: Asking for analysis of Ready features

The system SHALL, on `process_features` `update_spec`, report the specification as changed to the project registry when at least one feature is Ready, without changing its text or version. With no Ready feature it does nothing and says so.

#### Scenario: One feature is Ready

- **Given** an `Analyzed` project with one Ready feature
- **When** `update_spec` is called
- **Then** the project is marked `SpecificationModified` and the specification's version is unchanged

#### Scenario: Only drafts

- **Given** a specification whose features are all Draft
- **When** `update_spec` is called
- **Then** the reply says there are no Ready features, and the project is not marked

### Requirement: Listing features

The system SHALL list features in two ways: `manage_feature` `list` shows every feature with status, priority, name and description cut to 50 characters, then each feature's decisions; `process_features` `list` shows only Draft features, with descriptions cut to 60 characters and a note of how many others are Ready.

#### Scenario: All features

- **Given** a Draft feature and a Completed feature with one approved decision `D1`
- **When** `manage_feature` `list` is called
- **Then** both features are shown, followed by `D1`, its state and the person's reason

#### Scenario: Drafts only

- **Given** the same two features
- **When** `process_features` `list` is called
- **Then** only the Draft feature is shown

### Requirement: Decisions are kept only with the lifecycle layer

The system SHALL refuse `add_decision` and `decide` of `manage_feature` when the specification's project does not have the lifecycle layer switched on, or has no project.

#### Scenario: Layer off

- **Given** a project with the lifecycle layer off
- **When** `add_decision` is called for one of its features
- **Then** the reply says the project does not use the lifecycle layer and its features are built whole, and nothing is recorded

### Requirement: Proposing a decision

The system SHALL record a choice with `add_decision` as a Proposed decision on a Draft or Ready feature, numbered `D1`, `D2` and so on within that feature. `feature_name`, `decision` and `recommendation` are all required.

#### Scenario: The second choice

- **Given** a Draft feature that has decision `D1`
- **When** `add_decision` is called with a text and a recommendation
- **Then** the feature gets `D2` in state Proposed with that recommendation

#### Scenario: The feature is already planned

- **Given** a feature with status AssignedToWyvern
- **When** `add_decision` is called for it
- **Then** the reply is an error saying to record the choice on a new feature

### Requirement: Deciding needs a verdict and a reason

The system SHALL set a decision, with `decide`, to approved, deferred, changed or removed only with a reason. Setting it back to proposed is refused. A `changed` verdict may give `new_text`, which replaces the decision's text.

#### Scenario: No reason

- **Given** the proposed decision `D1`
- **When** `decide` is called with state `approved` and no reason
- **Then** the reply is "Error: A decision needs the person's reason." and `D1` stays Proposed

#### Scenario: Changed form

- **Given** the decision `D1` "Customers can pay by card"
- **When** it is decided `changed` with a reason and the new text "Customers can pay by card or transfer"
- **Then** `D1` has the new text and state Changed

### Requirement: Decision changes are never lost

The system SHALL add every verdict to the decision's own history with its time, the state before and after, the reason, and the former text when it was altered. There is no action that deletes a decision, and a decided one can be decided again.

#### Scenario: Decided twice

- **Given** `D1` deferred with the reason "not in the first release"
- **When** it is later approved with the reason "a customer needs it"
- **Then** it is Approved, and its history holds both changes, oldest first

### Requirement: A late approval does not reopen a planned feature

The system SHALL record a verdict on a feature in any status, and SHALL say in the reply, for an approved or changed decision on a feature past Ready, that it is not planned now and needs a new feature.

#### Scenario: Approved after completion

- **Given** a Completed feature with the deferred decision `D2`
- **When** `D2` is approved with a reason
- **Then** `D2` is Approved, the feature stays Completed, and the reply says to create a new feature to build it

### Requirement: Which decisions are to be built

The system SHALL report as buildable only the approved and changed decisions of a feature. A feature with no decisions is built whole; a feature with decisions but none approved or changed has nothing to build.

#### Scenario: Mixed decisions

- **Given** a feature with `D1` approved, `D2` proposed and `D3` removed
- **When** its buildable part is asked for
- **Then** it is `D1` only

#### Scenario: Nothing decided

- **Given** a feature whose only decision is proposed
- **When** its buildable part is asked for
- **Then** it is empty, which is different from "build it whole"

### Requirement: Decisions are a source for answering questions

The system SHALL give the feature decisions as text for the agents that answer questions, each with its state, the person's reason and what the state means: approved and changed "decided: build it", deferred "not to be built now", removed "not to be built", proposed "not decided yet, so it settles nothing". With no decisions there is no such text.

#### Scenario: A proposed decision

- **Given** a feature with the proposed decision `D1`
- **When** the source text is made
- **Then** the line for `D1` says "not decided yet, so it settles nothing"

### Requirement: Changes are recorded as history events

The system SHALL record these as events under the specification's id, when the event store is configured: creation and text updates (chat, REST and definitions), approval with the approver's name, and a feature added, modified or removed through the chat tools. Promoting a feature and decision changes record no event.

#### Scenario: Text updated

- **Given** a specification at version 1 with a recorded history
- **When** its text is updated
- **Then** a `SpecificationUpdated` event is added with the new text, both content hashes and version 2

#### Scenario: Feature deleted in chat

- **Given** the Draft feature `Login`
- **When** it is deleted with `delete_feature`
- **Then** a `FeatureRemoved` event is added with the reason "User requested deletion"

### Requirement: Simultaneous changes all reach the history

The system SHALL number a specification's events in sequence, and SHALL try an event again with the next free number when another writer took it, up to 32 attempts with a short random pause between them.

#### Scenario: Several writers

- **Given** ten changes of one specification recorded at the same moment
- **When** they compete for the next number
- **Then** all ten are recorded, each with its own number

### Requirement: A history failure does not fail the change

The system SHALL keep a saved change when recording its event fails, and SHALL NOT report the failure in the reply.

#### Scenario: Event store down

- **Given** an event store that refuses writes
- **When** a feature is created with `manage_feature`
- **Then** the feature is saved and the reply reports success

### Requirement: Viewing a specification's history

The system SHALL show, for `view_specification_history`, the current version, the content hash and a table of all recorded events with number, type, time and details. A specification the session has not loaded is read for the call when the caller can see its project.

#### Scenario: Events exist

- **Given** a specification that was created and then updated
- **When** its history is viewed
- **Then** the table lists `SpecificationCreated` and `SpecificationUpdated` and ends with "2 event(s) recorded"

#### Scenario: Unknown name

- **Given** no visible specification named `ghost`
- **When** its history is viewed
- **Then** the reply is "Error: Specification 'ghost' not found"

### Requirement: History without recorded events

The system SHALL show, when there are no recorded events or they cannot be read, the versions made in the current session, newest first. These are kept in memory only. With none, it says that no version history is available.

#### Scenario: Event store unreadable

- **Given** a session that updated a specification twice, and an event store that cannot be read
- **When** the history is viewed
- **Then** both versions are listed, the newest first

#### Scenario: Nothing to show

- **Given** a freshly loaded specification with no recorded events
- **When** the history is viewed
- **Then** the reply says "No version history available"
