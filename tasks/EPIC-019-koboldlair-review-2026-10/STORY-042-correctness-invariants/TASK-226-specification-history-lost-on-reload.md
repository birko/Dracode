---
id: TASK-226
parent: STORY-042
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-26
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-045]
pr: null
github-issue: null
jira-key: null
---

# A specification's history is lost on every reload: its id is never saved

## Context

Found 2026-11-26 in TASK-207's human test. Asked for a project's specification history, Dragon's
`view_specification_history` answered "Specification 'notes207' not found", although the specification loads fine.

- `Specification.Id` (`DraCode.KoboldLair/Models/Projects/Specification.cs`) is a new GUID every time a `Specification`
  is constructed, and `SpecificationService` never saves or restores it (`specification.features.json` carries the
  version and hash, not the id).
- History events (`SpecificationEventService`, the Birko event store) are keyed by that id, so the events recorded in one
  Dragon session belong to an id no later load has: no specification keeps a history across a reload or a restart.
- `SpecificationHistoryTool` looks the specification up only in Dragon's session's own loaded specifications, so one
  this session did not load is "not found".
- TASK-207 writes what the person defines into the specification as a new version; that version is saved but not in
  the history, for the reasons above.

## Acceptance criteria

- [x] A specification's id is stable: saved with the specification and the same on every load (an existing project gets
      one on first load, kept from then on); a test pins it, red today
- [x] The history tool finds a project's specification whether or not this session loaded it, and lists its events
- [x] A specification change made outside Dragon's chat — the REST update, a definition (TASK-207) — is recorded in the
      history like one Dragon makes
- [x] History recorded before the change: either still found (a stated migration) or stated as lost

## Human test plan

- [x] On a throwaway server, change a specification through Dragon, restart, and ask Dragon for the history: both
      versions are listed; answer a "defines it" question and the definition appears as a version too

## Implementation plan

Decided by the person (2026-11-28): the id lives in the features sidecar; older history is migrated as far as it can be
found; the unused `Project.Tracking.SpecificationId` becomes a mirror of the id.

1. `Specification.IdStored`; the sidecar carries `specificationId` (`PersistFeaturesAsync` writes it once settled, and
   keeps one already saved; `LoadFeaturesAsync` reads it).
2. `SpecificationService.EnsureIdAsync(spec, events)`: the saved id, else on first load the older history is gathered
   under a new id, saved, and mirrored. `LoadByNameAsync` settles it; `EventService` makes `SaveContentAsync` (REST, a
   definition) record Created / Updated with the previous hash.
3. `SpecificationEventService.GatherHistoryAsync`: streams that created a specification of this name (and project, when
   both say), plus every stream linked to them or to the current content and features by an update's content hashes
   or a feature event's feature id (an empty specification's hash links nothing); their events copied, oldest first,
   under the new id; the old streams left as they are. The scan (`DataStores.SpecificationEventScan`) reads the event
   store's own rows: SQL's `__Events` (`DomainEventModel`), else the factory's `EventRecord` store.
4. Dragon's tools record under the settled id (`EnsureIdAsync`): load, create (before the project registers), update
   (which now reads the "previous" hash before the bump and saves the sidecar's version and hash), feature add, modify,
   remove. Sage's `view_specification_history` gets the event service (it had none, so it only ever showed the
   in-memory fallback) and a loader for a specification this session did not load, among the caller's projects.
5. The mirror: `ProjectService.MirrorSpecificationIdAsync` (`SpecificationEventService.IdAssigned`, set in Program.cs),
   `RegisterProject` reads the saved id, and a reset no longer clears it.

## Notes

- Tests: `SpecificationHistoryTests` (stable id across loads and a restart; REST and definition changes recorded;
  migration by name and hash chain, run once; migration by feature id when hashes do not chain; Dragon then REST
  changes chain and the history shows their details; the history tool finds an unloaded specification; the project
  mirror), and `EveryStoreOnEveryDatabaseTests` now checks the scan, run live on SQLite, InMemory, PostgreSQL and
  MongoDB. Full suite 855 passed.
- Human test (the TASK-214 throwaway server, whose `diner-orders` history lay in three streams under old ids, live
  model): on first load the server logged "Gathered 5 earlier event(s) … from 3 stream(s)", and the id was saved. A
  REST change and then a change Dragon made through Sage were recorded (the second's previous hash is the first's new
  one). After a restart the history tool, run in a fresh process on that database, lists all seven events with their
  versions.
- Found while testing:
  - the old Dragon update recorded "previous" = new hash (read after the bump), so its updates never chained; fixed
    here, and that is why the migration also links by feature id;
  - the Dragon update never saved the sidecar's version and hash, so the next change's previous hash was stale; fixed
    here;
  - the history's details column showed the event type for every update (a numeric field read as a string); fixed
    here.
- Seen, not this task's:
  - an approval is never recorded as a history event (nothing calls `RecordSpecificationApprovedAsync`);
  - Dragon twice reported what had not happened: "Done — edited blind" with no tool call, and a history table with
    six rows and a future timestamp after the tool returned seven. The tool's output was right both times.
- Older history that cannot be found: a stream with only feature events about features the specification no longer
  has, or updates whose hashes link to nothing found, stays where it is.
