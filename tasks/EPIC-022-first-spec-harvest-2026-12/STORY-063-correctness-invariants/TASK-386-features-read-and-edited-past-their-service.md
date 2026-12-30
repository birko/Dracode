---
id: TASK-386
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-29, SH-67, SH-90, SH-100, SH-101, SH-102, SH-103, SH-105]
pr: null
github-issue: null
jira-key: null
---

# Features read and edited past their service

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-29 (P2).** list_projects always shows 0 features and never the draft-features warning.
  - Where: `DraCode.KoboldLair.Server/Services/DragonService.cs:2523`
  - When: Asking Dragon to list projects that have features: every one shows 0 and drafts are never pointed out.
  - Fix: Count through SpecificationService's feature loading instead of parsing the file by hand.
- **SH-67 (P2).** Wyrm's pre-analysis never sees the project's features.
  - Where: `DraCode.KoboldLair.Server/Services/WyrmProcessingService.cs RunWyrmAsync (the features context)`
  - When: Any project with recorded features: Wyrm's languages, agent types, constraints and records are made from the specification text alone.
  - Fix: Load the features through SpecificationService.LoadFeaturesAsync and use the typed values.
- **SH-90 (P3).** REST deletes a feature in any status, while Dragon's delete_feature allows Draft only.
  - Where: `DraCode.KoboldLair.Server/Api/ResourceEndpoints.cs:305`
  - When: A REST caller deletes a feature that is assigned or in progress.
  - Fix: Answer 409 unless the feature is Draft, as delete_feature does, through one shared rule.
- **SH-100 (P3).** A feature deletion is recorded with the feature's name as its id.
  - Where: `DraCode.KoboldLair/Agents/Tools/DeleteFeatureTool.cs:111`
  - When: A Draft feature is deleted through Dragon; the mixed history also needs a specification without a stored id, or a reused name.
  - Fix: Take the matched feature's Id inside WithFeatures and pass it.
- **SH-101 (P3).** The content hash is left empty when Dragon creates a specification.
  - Where: `DraCode.KoboldLair/Agents/Tools/SpecificationManagementTool.cs:298`
  - When: Every specification created through Dragon, until its first update.
  - Fix: Set ContentHash = Specification.ComputeHash(content) in the initializer.
- **SH-102 (P3).** The specification and feature validators are registered but never applied.
  - Where: `DraCode.KoboldLair/Agents/SubAgents/SageAgent.cs:76`
  - When: Dragon creates a specification with almost no text, or a feature with an empty name or description.
  - Fix: Pass the validators through DragonService and SageAgent to both tools, or delete the validators and check in the tools.
- **SH-103 (P3).** Features are listed in alphabetical, not real, priority order.
  - Where: `DraCode.KoboldLair/Agents/Tools/ProcessFeaturesTool.cs:89; FeatureManagementTool.cs:354`
  - When: A specification with a low and a medium draft feature, listed in chat.
  - Fix: Sort by a rank function over the priority words in both lists.
- **SH-105 (P3).** Features added or removed over REST are missing from the specification's history.
  - Where: `DraCode.KoboldLair.Server/Api/ResourceEndpoints.cs MapPost/MapDelete /projects/{id}/features`
  - When: An API client or service key adds a feature, or deletes one that is InProgress: no history event, and the feature record and its decisions are gone.
  - Fix: Share one add/remove path with the chat tools: record the event, and answer 409 for a non-Draft delete.

## Acceptance criteria

- [x] SH-29 no longer happens
- [x] SH-67 no longer happens
- [x] SH-90 no longer happens
- [x] SH-100 no longer happens
- [x] SH-101 no longer happens
- [x] SH-102 no longer happens
- [x] SH-103 no longer happens
- [x] SH-105 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests (`SpecificationHistoryTests`, `ResourceEndpointsTests`, `WyrmPreAnalysisTests`, `CouncilAccessTests`).

## Implementation plan

- `SpecificationService.AddFeatureAsync` / `RemoveFeatureAsync` are the one way to add or remove a feature, for Dragon's tools
  and REST: the validator, the Draft-only rule, the save and the history event. REST answers 409 for a feature past Draft.
- `list_projects` and Wyrm read features through the service; Wyrm's lasting records still quote the specification alone.
- `manage_specification` applies `SpecificationValidator` itself and stores the content hash on creation. The feature rule
  asks for a name and a description of any length: REST already took short ones. The unused registrations are gone.
- A feature change that cannot be saved is now an error in chat, not a success with a warning.
- Lists sort by `SpecificationService.PriorityRank`.
