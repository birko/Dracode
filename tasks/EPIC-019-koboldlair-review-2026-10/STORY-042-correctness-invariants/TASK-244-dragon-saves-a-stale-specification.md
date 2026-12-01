---
id: TASK-244
parent: STORY-042
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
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

- [ ] A failing test first: a definition appended after a Dragon session loaded the specification is still there after
      that session's next `update`, or the update is refused
- [ ] Feature changes from Dragon's tools (add, update, delete, decisions) are applied to a fresh load of the features
      inside the per-project lock, so a feature added over REST, or by another session, survives
- [ ] A specification `update` from Dragon refuses, inside the lock, when the file's version is no longer the one the
      session loaded, with a reply telling Dragon to reload the specification and redo the change; the session's copy is
      refreshed
- [ ] The version never goes backwards; the suite stays green

## Out of scope

- Merging two edits of the specification text automatically
- Cross-process locking (single server, as TASK-075)

## Human test plan

- [ ] On a throwaway server with the live model: load a project in Dragon, answer a question the specification does not
      cover (its definition is written), then ask Dragon to change the specification; the definition is still in
      `specification.md`, or Dragon reloads and keeps it

## Implementation plan

_Populated by `/tasks plan TASK-244` — leave empty until then._
