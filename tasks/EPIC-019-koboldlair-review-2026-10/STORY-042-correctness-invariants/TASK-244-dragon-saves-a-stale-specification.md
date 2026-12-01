---
id: TASK-244
parent: STORY-042
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-01
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-075]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-051]
pr: null
github-issue: null
jira-key: null
---

# Dragon saves its stale copy of a specification over changes made since it loaded it

## Context

Found 2026-12-01 at TASK-075's close, from reading the code (not yet reproduced). A Dragon session keeps the
specifications it loaded in memory (`SpecificationManagementTool` / `FeatureManagementTool`, the shared
`Dictionary<string, Specification>`) and saves that copy without reading the files again:

- `manage_specification update` writes the whole text the model gave (`File.WriteAllTextAsync(fullPath, content)`),
  then raises the version of the cached copy and persists its features;
- a feature change persists the cached feature list (`SpecificationService.PersistFeaturesAsync(spec)`).

Whatever changed the files after the session loaded them is overwritten, silently:

1. **A definition written from an answer** (TASK-207, `SpecificationService.AppendDefinitionAsync`): a person answers a
   question the specification did not cover, the server appends "- question — answer" under `## Definitions`, and
   Dragon's next `update` writes its older text back. The most likely path: nothing outside the normal flow is needed.
2. **A REST edit** (`/api/v1/projects/{id}/specification`, `/features`; an API client, later the CLI).
3. **Another Dragon session** on the same project (two tabs or two people), each with its own copy.

The version can also go backwards, since the stale copy's version is the one raised. TASK-075 made REST edits take a
per-project lock (`SpecificationService.WithSpecificationAsync`); Dragon's tools do not take it.

## Acceptance criteria

- [x] A failing test first: a definition appended after a Dragon session loaded the specification is still there after
      that session's next `update`, or the update is refused
- [x] Feature changes from Dragon's tools (add, update, delete, decisions) are applied to a fresh load of the features
      inside the per-project lock, so a feature added over REST, or by another session, survives
- [x] A specification `update` from Dragon refuses, inside the lock, when the file's version is no longer the one the
      session loaded, with a reply telling Dragon to reload the specification and redo the change; the session's copy is
      refreshed
- [x] The version never goes backwards; the suite stays green

## Out of scope

- Merging two edits of the specification text automatically
- Cross-process locking (single server, as TASK-075)

## Human test plan

- [x] On a throwaway server with the live model: load a project in Dragon, answer a question the specification does not
      cover (its definition is written), then ask Dragon to change the specification; the definition is still in
      `specification.md`, or Dragon reloads and keeps it

## Implementation plan

Decided with the owner 2026-12-01: Wyvern's save is fixed here too (same bug); a refused update's reply carries the
current text, so Dragon can redo its change in the same turn.

1. Red: `StaleSpecificationTests` (7; all failing before the change): a definition appended after Dragon loaded the
   specification makes Dragon's update refused (nothing saved, the session's copy refreshed, the current text in the
   reply), and the redone update keeps it with the version going on from the file's; a feature added over REST survives
   Dragon's feature create, its delete of another feature and its specification update; two Dragon sessions keep each
   other's features; a REST text change refuses Dragon's update and the version never goes back; a feature added while
   Wyvern analysed survives, and Wyvern's assignment (status, task id) is kept.
2. `SpecificationService`: the TASK-075 gate is also reachable by folder (`GateForFolder`), with `EditAsync(spec,
   change)` (gate, then `RefreshAsync`: the text and the sidecar's features, version and hash read again, then the
   change), `UnderGateAsync(folder, work)` and `RefreshAsync`.
3. `FeatureManagementTool`, `ProcessFeaturesTool` and `DeleteFeatureTool` run their action inside `EditAsync`.
4. `SpecificationManagementTool` update: the save runs under the gate (`SaveUpdateAsync`); when the file's text is not
   the session's, it refuses, refreshes the session's copy and returns the current text; otherwise it reloads the
   features and version before raising the version.
5. `Wyvern.SaveAnalyzedFeaturesAsync`: the analysis's task ids, and the covered features' status, branch and time, are
   re-applied by feature id inside `EditAsync`, replacing the plain save of its long-held copy.

## Notes

- **Tests:** 920 / 920 (+7). Disabling the refresh fails 6 of the 7 (the seventh, Dragon's update keeping a REST
  feature, is held by the update's own feature reload).
- Two of my test mistakes on the way, both caught: the Wyvern test passed before the change because Wyvern asks the
  model again after saving (the structure) and the stub re-added the feature then; and the feature helper used `name`
  for `feature_name`, so the tool refused silently. The stub now acts once, and the helper asserts the tool's success.
- **Human test (live, 2026-12-01, the LAN model):** Dragon created `tea-shop` (version 1); a REST `PUT` then added a
  `## Definitions` line (version 2), standing in for a definition written from an answer, which changes the file the
  same way; asked to add a teapot paragraph, Dragon's first update was refused (the receipt: "Failed: Sage:
  manage_specification update"), Sage redid it on the current text in the same turn, and the file kept the definition
  with the paragraph added, version 3. Dragon told the person the specification had changed under it and was kept.
- Not covered: the Dragon session's `load` and `create`, which read or write a new file and hold nothing stale.
