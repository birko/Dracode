---
id: TASK-075
parent: STORY-016
feature: FEATURE-018
status: done
priority: P2
assignee: ai
created: 2026-06-28
depends-on: [TASK-043, TASK-139]
blocks: []
pr: 130
github-issue: null
jira-key: null
---

# Serialize concurrent REST spec/feature edits (lost-update guard)

## Context

The REST feature endpoints (TASK-043) do load-modify-write: `SpecificationService.LoadByNameAsync` →
`spec.WithFeatures(...)` → `PersistFeaturesAsync`. But `LoadByNameAsync` returns a **fresh**
`Specification` (with its own `_lock`) each call, so two concurrent `POST`/`DELETE /features` requests
read the same `specification.features.json`, mutate independent copies, and the later write wins — a
silent lost update. The Dragon tools don't have this problem because they share one cached
`Specification` instance per name and serialize on its lock; the stateless REST path has no
cross-request serialization. `Specification._lock` protects only the in-memory list, giving false
comfort. Surfaced by the TASK-043 code review.

## Acceptance criteria

- [x] Concurrent feature add/delete on the same project no longer lose writes — serialize the
      read-modify-write per project (e.g. a per-project `SemaphoreSlim` in `SpecificationService`, or an
      optimistic version/ETag check on the features sidecar)
- [x] The same guard covers `PUT /projects/{id}/specification` ↔ feature edits that both touch the
      version/hash
- [x] Test: fire N concurrent feature POSTs at one project → all N features present afterward

## Out of scope

- Cross-process locking (single-server assumption holds for now)
- The Dragon-session path (already serialized via the shared cached instance)

## Human test plan

- [x] N/A — covered by the concurrency test (no human-visible surface)

## Implementation plan

Decided with the owner 2026-12-01: a per-project lock on the server (no version check for clients to handle).

1. Red (`ResourceEndpointsTests`, all three failing on every run before the change): 20 concurrent feature POSTs all
   land; 4 deletes racing 8 adds leave exactly the expected 12; 5 specification PUTs racing 10 feature POSTs leave all
   10 features, version 6 (1 + 5) and the stored hash the stored text's.
2. `SpecificationService`: a static `SemaphoreSlim` per project folder (full path, case-insensitive), shared by every
   instance; `WithSpecificationAsync(name, work)` loads and runs the edit under it; `SaveContentAsync` takes it
   (through an ungated `SaveContentCoreAsync`); `AppendDefinitionAsync` edits under it (its text built by
   `WithDefinition`), so a definition written from an answer cannot race a REST edit either.
3. The REST feature POST and DELETE edit inside `WithSpecificationAsync`.

## Notes

- **Tests:** 913 / 913 (+3); the three pass on three runs in a row.
- **Human test:** N/A as planned.
- Dragon's council tools still edit their session's cached specification and save it directly, out of scope here. A
  Dragon save and a REST edit of one project at the same moment can still overwrite each other; that would need the
  tools to edit through `WithSpecificationAsync` too. Filed as TASK-244 (STORY-042), with the other ways it loses
  changes (a definition written from an answer, another Dragon session).
- With this, every FEATURE-018 task is done; the feature waits for its review gate.
