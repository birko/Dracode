---
id: TASK-128
parent: STORY-040
feature: null
status: done
priority: P2
assignee: ai
created: 2026-10-08
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Persist circuit-breaker state and usage through Birko.AI.Resilience stores

## Context

`Program.cs` builds `new ProviderCircuitBreaker(logger: logger)` with no store and logs "in-memory state persistence" — breaker state is lost on restart. `SqlUsageRepository.cs` (171) + `UsageRecordEntity.cs` (66) aggregate in memory. EPIC-016's table claims circuit-breaker state is in the DB; it is not.

Framework side: Birko TASK-530 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] Breaker uses the framework store; state survives a restart
- [x] Usage via the framework store; `SqlUsageRepository` and both entities deleted
- [x] EPIC-016's table corrected

## Out of scope

- The framework change itself (Birko TASK-530)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

Decided with the user 2026-12-02:

- **Birko first.** The three queries DraCode used that Birko's store lacked (spend per project, usage by provider and
  project, a project's records) and UTC marks on Birko's two models were asked of the framework session.
  - They came as Birko TASK-1047 (37e9b547), pushed in 7326bab2.
  - That commit also moved `[UtcField]` to `Birko.Data.Models` as `UtcFieldAttribute`.
- **Usage history: start fresh, delete the old.** DraCode's own `usage_records` table (a `UsageRecordEntity` collection
  on MongoDB) is dropped. Birko's `DestroyAsync` on a throwaway model per name runs `DROP TABLE IF EXISTS` on SQL, so
  every start may ask.

## Notes

- **Done 2026-12-02.**
  - `ResilienceStores.CircuitBreakerAsync(factory)`: schema, then `StoreCircuitBreakerStore`, then
    `LoadPersistedStateAsync`. Registered in `Program.cs`; `ShutdownFlushService` flushes the breaker's last writes.
  - `ResilienceStores.UsageAsync(factory)`: drops the old table and collection, creates the schema, and returns
    `StoreUsageRepository` as Birko's `IUsageRepository`. `BudgetSettingsService`, `ProjectStatsService` and the cost
    endpoint read through it.
  - Deleted: `SqlUsageRepository`, DraCode's `UsageRecordEntity`, and `SqlUsageRepositoryTests`. Those tests checked
    DraCode's own column repair, now moot, and the queries, which are now Birko's and tested there. DraCode's endpoint
    tests still exercise the queries through the API.
  - A failed usage write no longer gets swallowed by the repository: Birko's store throws. `TrackedLlmProvider` records
    inside a try, so a model call never fails on it.
  - `StoredTimesStayUtcTests` now names `UtcFieldAttribute` (Birko's move); DraCode's main needs this against Birko
    7326bab2.
- **Tests.**
  - `CircuitBreakerPersistenceTests` (3):
    - an open circuit stays open across a restart, with a closed circuit's failure count kept;
    - a reset stays closed;
    - the server's own registration, across two hosts.
  - `UsageStoreTests` (2): the old table is dropped and new usage recorded; usage reads back after a restart, in UTC.
  - The usage tests now build Birko's entity. `EveryStoreOnEveryDatabaseTests` stamps `CreatedAt`/`UpdatedAt`, as
    `CostTrackingService` does.
  - Mutations:
    - not loading the stored state fails 2 tests;
    - the server's breaker without a store fails the host test;
    - keeping the old table fails the drop test.
  - Full suite 1004/1004.
- **Human test:** N/A, as planned.
