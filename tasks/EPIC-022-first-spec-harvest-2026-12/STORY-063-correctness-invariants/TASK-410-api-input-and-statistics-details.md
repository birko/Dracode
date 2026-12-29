---
id: TASK-410
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-88, SH-91, SH-108, SH-167, SH-168]
pr: null
github-issue: null
jira-key: null
---

# API: unchecked input and wrong statistics

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-88 (P3).** Saving a named layout called "current" overwrites the person's current layout instead.
  - Where: `DraCode.KoboldLair.Server/Api/LayoutEndpoints.cs:58`
  - When: A person names a layout 'current' (any case, as routes ignore case).
  - Fix: Refuse 'current' as a layout name in the client with a message, or move the named layouts to a path of their own.
- **SH-91 (P3).** A plain HTTP request to /wyvern, /dragon or /kobold probably answers 500, not the 404 the comment promises.
  - Where: `DraCode.KoboldLair.Server/Program.cs:1273`
  - When: A plain GET to /wyvern, /dragon or /kobold with sign-in off, or by an authenticated caller.
  - Fix: In Birko's WebSocketMiddleware or MapWebSocketEndpoint, end a non-WebSocket request with 400 or 404 instead of calling next.
- **SH-108 (P3).** PATCH with a non-number for a numeric setting throws instead of answering 400.
  - Where: `DraCode.KoboldLair.Server/Api/DecisionGateEndpoints.cs Apply (three TryGetInt32 calls)`
  - When: PATCH /projects/{id}/decision-gate with {"maxQuestionsPerTask":"5"} from an API client.
  - Fix: Check value.ValueKind == Number before each TryGetInt32.
- **SH-167 (P3).** get_comparison leaves out the tasks of areas without a live Drake once any other area of the project has one.
  - Where: `DraCode.KoboldLair.Server/Services/CommandHandlers/MetricsCommandHandler.cs:186`
  - When: A /wyvern client asks for get_comparison while one area is finished and another still runs.
  - Fix: Read each area from its live Drake, else from its file.
- **SH-168 (P3).** get_hierarchy reports a project as analyzed when its analysis failed.
  - Where: `DraCode.KoboldLair.Server/Services/CommandHandlers/StatsCommandHandler.cs:59`
  - When: A /wyvern client asks for get_hierarchy after a project's first analysis failed.
  - Fix: Use wyvern.Analysis != null (or AnalyzedAt).

## Acceptance criteria

- [ ] SH-88 no longer happens
- [ ] SH-91 no longer happens
- [ ] SH-108 no longer happens
- [ ] SH-167 no longer happens
- [ ] SH-168 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-410` — leave empty until then._
