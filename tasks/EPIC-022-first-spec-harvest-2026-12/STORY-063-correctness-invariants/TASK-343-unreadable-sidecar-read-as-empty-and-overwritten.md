---
id: TASK-343
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P0
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-96, SH-191, SH-192]
pr: 274
github-issue: null
jira-key: null
---

# An unreadable features or conventions file is read as empty, then overwritten

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-96.** `DraCode.KoboldLair/Services/SpecificationService.cs:152`. PersistFeaturesAsync writes
  specification.features.json with File.WriteAllTextAsync (not swapped in), so a kill mid-save can leave a cut-off
  file. On the next LoadByNameAsync (e.g. GET /projects/{id}/specification), LoadFeaturesAsync swallows the parse
  error (features empty, version 1), ReadStoredId returns null for the same reason, and EnsureIdAsync persists a new
  sidecar with a new id and no features over the damaged file, with no log line. The same can happen when an ungated
  GET reads while another request is writing the sidecar.
- **SH-191.** `DraCode.KoboldLair/Services/ProjectLayer.cs:115`. SpecificationService.LoadFeaturesAsync swallows every
  error (SpecificationService.cs:276) and leaves the feature list empty; the sidecar is written with a plain
  File.WriteAllTextAsync (line 225), so a refresh running during a save, or a file truncated by a kill, reads as no
  features. ProjectLayer.RenderFeaturesAsync then deletes all docs/features/FEATURE-* folders, writes "No features
  yet", and the deletion is committed when lifecycle commits are on. The folders return only at a later refresh that
  can read the sidecar.
- **SH-192.** `DraCode.KoboldLair/Services/ProjectConventions.cs:72`. LoadAsync returns an empty document on
  JsonException with no log. The next Wyrm run is told there are no records, merges into the empty document and saves
  over the file, so earlier records and retired reasons are gone and ids restart at 1. SaveAsync writes with
  File.WriteAllTextAsync rather than through a temp file, so a kill during a save can produce that file. The class
  comment says a record is never deleted.

## Acceptance criteria

- [x] A features sidecar or `project-conventions.json` that does not parse is an error the project shows, never an
      empty document
- [x] Nothing saves over an unreadable file, and no rendered feature folder is deleted because of one
- [x] Both files are written through a temp file swapped in (`AtomicText`)
- [x] Tests: a truncated file on load, on `EnsureIdAsync`, on the layer's rendering and on Wyrm's merge

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-343` — leave empty until then._
