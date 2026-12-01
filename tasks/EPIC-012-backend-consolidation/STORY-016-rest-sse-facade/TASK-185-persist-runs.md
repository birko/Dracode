---
id: TASK-185
parent: STORY-016
feature: FEATURE-026
status: done
priority: P3
assignee: agent
created: 2026-11-22
depends-on: [TASK-155, TASK-138]
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# Runs survive a server restart

## Context

Found at TASK-155's close, where it was out of scope. `RunRegistry` (`DraCode.KoboldLair/Services/RunRegistry.cs`)
keeps every run's record in memory only, so a server restart empties `GET /api/v1/runs`, the Runs tab and
`GET /api/v1/runs/{id}` (a poller then gets 404 for a run that existed). A run still in flight when the server stops
also never reaches a terminal state.

Store the records (run id, owner, mode, project and task, prompt, status, steps, start and end times, summary) in the
SQLite database like the other stores (`SqliteDatabaseSettings.For`, WAL), write them as the folded status changes, and
load them at startup. A run found Pending or Running at startup has no live Kobold behind it any more: mark it Failed
with a reason ("server restarted"). Keep the existing cap and pruning of old terminal runs.

## Acceptance criteria

- [x] After a server restart, `GET /api/v1/runs` and `GET /api/v1/runs/{id}` return the runs from before it, owner-scoped
      as now
- [x] A run that was in flight at the restart reads Failed with a reason, not Pending or Running for ever
- [x] Old terminal runs are still pruned, so the table does not grow without bound
- [x] Server tests cover the round trip, the in-flight case and pruning; the suite stays green

## Out of scope

- Resuming an interrupted run
- Listing the pipeline's own Kobold runs (TASK-184)

## Human test plan

- [x] Start an ad-hoc run, let it finish, restart the server: it is still in the Runs tab with its status

## Implementation plan

1. Red: `RunPersistenceTests` (a registry over a temporary SQLite file, a restart being a new registry on it: a finished
   run reads the same, runs in flight read Failed "server restarted" and stay so, owner scope, a pruned run deleted
   from the table, only the newest up to the cap kept at startup, a record written only when it changes),
   `RunsSurviveRestartTests` (two hosts on one projects folder, through the API) and the run store in
   `EveryStoreOnEveryDatabaseTests`. Did not compile without `IRunStore` / `SqlRunRepository`.
2. `RunEntity` (`runs`, moments `[UtcField]`, the state as its number; `RunState` given explicit values) and
   `SqlRunRepository` (`IRunStore`: load all, upsert by run id, delete) on the shared store factory.
3. `RunRegistry` takes the store: when a fold changes what a record shows (state, steps, summary, end), its snapshot is
   queued; one writer stores the queue in order, off the event fold; pruning deletes; `LoadAsync` at startup (newest up
   to the cap, the rest deleted, in-flight ones Failed); `FlushAsync`.
4. `Program.cs` registers the store and loads the registry; `ShutdownFlushService` flushes it.

## Notes

- **Decided 2026-12-01 (owner):** (1) the store comes from the shared Birko `IStoreFactory` (`StoreRepository<T>`), like
  every store since TASK-200/229, so it runs on SQLite, PostgreSQL and MongoDB; `EveryStoreOnEveryDatabaseTests` is
  extended with it (the Context's "SQLite" predates that rule). (2) A record is written when it changes: registered,
  Pending→Running, step counts, terminal; not on every event. (3) The cap keeps its rule in the database too: when over
  it, the oldest terminal runs are deleted from memory and the table; at startup only the newest 1000 are loaded and the
  rest deleted.
- **Built:** run records in the `runs` table through the shared store factory (all three databases), written on change
  by one ordered writer so the event fold never waits on the database; loaded at startup.
- **Tests:** 890 / 890 (+10: 7 registry, 1 API restart, the every-database row, the journal-mode list). Mutations: writing
  on every event fails the write-on-change test; no delete on prune fails the pruning test; no restart failure fails
  the in-flight test and the API test.
- **Human test (live, 2026-12-01):** on a throwaway server with the LAN model, an ad-hoc run finished and a second one
  was mid-`sleep 75` when the server was killed outright (no graceful flush). After a restart, `GET /api/v1/runs`
  listed both: the first `completed` with its summary and prompt, the second `failed`, "server restarted"; another
  caller saw none. A further restart kept the failure's time, so it is stored. Checked through the API that the Runs
  tab reads, not in the browser.
- The first restart showed the run still `running`: the server was running the build left by a mutation check (the test
  build also writes the server's `bin`). Rebuilt and rerun, it read correctly. Rebuild after a mutation before a live test.
