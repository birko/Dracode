---
id: TASK-351
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-65, SH-195, SH-198, SH-218]
pr: null
github-issue: null
jira-key: null
---

# A finished feature is never marked complete, so "ready to merge" is never announced

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-65.** `DraCode.KoboldLair/Orchestrators/Drake.cs:1887`. Drake passes statuses keyed by TaskRecord.Id, a GUID
  (TaskRecord.cs:8). Wyvern.UpdateFeatureStatus (Wyvern.cs:340-376) looks them up by the analysis task id ('api-1').
  No lookup ever matches, so a feature whose tasks are all Done stays AssignedToWyvern. The existing test passes only
  because it hands in 't-1' keys itself. No other code sets these two statuses.
- **SH-195.** `DraCode.KoboldLair/Orchestrators/Drake.cs:1894`. UpdateFeatureStatus uses `var projectName = _projectId
  ?? "unknown"`. DrakeExecutionService creates Drakes with projectId: project.Id (a GUID), and Program.cs passes the
  value to NotifyFeatureBranchReady. The notification is stored at {ProjectsPath}/{guid}/notifications.json, while GET
  /notifications, GET /needs-you, the Git tab's merge and Dragon all look up by project.Name. The decision and
  escalation callbacks do resolve the name through the repository. The tests only call NotifyFeatureBranchReady with a
  name directly.
- **SH-218.** `DraCode.KoboldLair/Orchestrators/Drake.cs:1894`. UpdateFeatureStatus passes `_projectId ?? "unknown"`
  as projectName; Program.cs:542 hands it unchanged to NotifyFeatureBranchReady, which saves to
  {ProjectsPath}/{project id}/notifications.json. DrakeExecutionService creates Drakes with projectId: project.Id.
  GitEndpoints.cs:79, NeedsYouEndpoints.cs:74 and the bell read by project.Name. So a completed feature never shows as
  ready to merge, the merge has nothing to retire, and a stray folder named by the id appears.
  DecisionParking.RaiseDecisionCallback resolves the name correctly.

Two faults in a row: the ids never match, and the notification would then be filed under the project's id. Fixing only
the first leaves it invisible. A feature's tasks can sit in several areas while each Drake passes only its own area's,
so check that case too. The spec requirement "Finished features raise no notification" changes with this fix.

## Acceptance criteria

- [x] A feature whose tasks are all done becomes Completed, and one being worked on InProgress
- [x] Its `feature_branch_ready` notification is filed under the project's name and shows in the bell and in Needs
      you
- [x] Tests: through a Drake with real task ids, not ids handed in by the test

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by `FeatureCompletionTests`: the server's own services, its Drakes, a real git repository and REST.

## Implementation plan

After each save of a task file, `DrakeFactory.UpdateFeatureProgressAsync` tells every feature's status from the saved task
files of all areas (`FeatureProgress`, by each task's `FeatureId`), saves it in the features file and raises the
notification under the project's name. Added to the findings above:

- the status was only changed in memory, so REST and the chat would not have shown it;
- a save between a task's Done and its commit does not count the task yet;
- the offer goes when the branch is merged, from the chat too (SH-198), or a task of the feature is reopened.
