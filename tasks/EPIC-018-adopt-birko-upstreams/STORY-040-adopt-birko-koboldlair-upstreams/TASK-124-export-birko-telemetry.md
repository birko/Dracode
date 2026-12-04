---
id: TASK-124
parent: STORY-040
feature: null
status: done
priority: P3
assignee: ai
created: 2026-10-08
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# ServiceDefaults does not export Birko's traces and metrics

## Context

`DraCode.ServiceDefaults/Extensions.cs` configures OpenTelemetry from the Aspire template but never adds Birko's
`ActivitySource` / `Meter` (`BirkoTelemetryConventions`) or calls `AddBirkoOpenTelemetry`, so store, AI and job
telemetry the framework emits never reaches the Aspire dashboard.

Found in the 2026-10-08 KoboldLair review.

## Acceptance criteria

- [x] Birko's sources and meters are registered in ServiceDefaults
- [x] A store call and an LLM call show up as spans in the Aspire dashboard

## Human test plan

Run AppHost, trigger a Kobold run, find Birko spans in the dashboard.

## Implementation plan

Decided with the user 2026-12-03/04:
- **LLM spans.** Birko had no AI telemetry. The user chose to have it added in Birko so every consumer gains it.
  Birko TASK-1063 (f4440232) added one `chat {model}` span per provider call, plus GenAI metrics.
- **Store spans.** Every store is wrapped. Birko.Telemetry carried ASP.NET Core parts, and the CLI shares DraCode.Birko,
  so Birko TASK-1062 (61d0dcc3) moved those parts into Birko.Telemetry.AspNetCore.
- **Store span names.** The names were unreadable, so Birko TASK-1064 (e8ef5e21) named the spans `{Entity}.{Operation}`
  with a short store type.
- **Registration.** ServiceDefaults registers `Birko.*` and `DraCode.*` by name, so it needs no Birko reference.

## Notes

- **Done 2026-12-04.**
  - `StoreRepository` wraps each store with `WithAsyncBulkInstrumentation`.
  - ServiceDefaults adds the `Birko.*` and `DraCode.*` sources and meters.
- **Found and fixed by the human test: a Dragon reply was filed under the wrong trace.**
  - `DragonRequestQueue` started its workers in its constructor. That ran inside the first `/dragon` connection, so the
    workers inherited its trace, and every later reply's `chat` span landed under that first connection.
  - Now each `DragonRequest` takes `Activity.Current`'s context when created (`TraceParent`).
  - The queue starts its workers with the execution context's flow suppressed.
  - Each reply runs as a `dragon reply` span (source `DraCode.KoboldLair.Dragon`) parented to its request.
- **Tests.**
  - `ServiceDefaultsTelemetryTests` (6): Birko's sources and meters are exported, others' are not.
  - `StoreTelemetryTests` (2): on SQLite and InMemory, a repository's calls are spans named `UserLayoutEntity.Read` /
    `.Create`, with no assembly-qualified type in any tag.
  - `LlmTelemetryTests` (2): a provider built through `KoboldLairAgentFactory` and wrapped in `TrackedLlmProvider` makes
    one `chat` span with provider, model and tokens, and an Error span on a failure, with no prompt text.
  - `DragonReplyTraceTests` (2): a reply's model call runs in the asking request's trace, not the first connection's,
    also for a request made outside any trace. It was red before the fix.
  - Mutations, each killed: no wrapper, no `Birko.*` source, no `Birko.*` meter, workers inheriting the creator's trace,
    a reply not parented to its request.
  - Full suite 1051/1051 (Release; the running AppHost held the Debug build); the solution builds.
- **Human test.** Run by the user 2026-12-04 in the Aspire dashboard (AppHost). One Dragon message, sent through the
  client host's `/dragon` proxy, gave one trace (88e08fd) holding:
  - the client's `GET /dragon` and the server's `GET /dragon`;
  - `UserEntity.Read` / `.Update` and `DragonHistoryEntity.Read` / `.Update`;
  - `dragon reply` → `chat glm-5.3` (1.57 s) → `HTTP POST 200 api.z.ai`.
- **Found on the way, filed.**
  - TASK-251: `KoboldLair:Data:Provider = InMemory` cannot start.
  - TASK-252: the web client's Dragon dock needs a token even when the server's sign-in is off, so under AppHost the
    chat box is disabled.
