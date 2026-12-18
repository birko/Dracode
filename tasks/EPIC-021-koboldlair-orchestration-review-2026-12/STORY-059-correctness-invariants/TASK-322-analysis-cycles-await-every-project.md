---
id: TASK-322
parent: STORY-059
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# Wyrm's, Wyvern's and the verification cycles wait for every project, so one slow analysis or check delays every other project's

## Context

Filed after TASK-290, which stopped the execution cycle from waiting on every project's runs. The two analysis
services still do what it did:

- `WyrmProcessingService.ExecuteCycleAsync` (`DraCode.KoboldLair.Server/Services/WyrmProcessingService.cs`, about line
  52) awaits `Task.WhenAll` of every New project's pre-analysis.
- `WyvernProcessingService` awaits `Task.WhenAll` of every analysis (about line 92) and then of every re-analysis of a
  changed specification (about line 150), one after the other.
- `WyvernVerificationService.ExecuteCycleAsync` (about line 56) awaits every project's verification, whose steps run
  whole builds and test suites (`VerificationCheckRunner`), each up to its timeout.
- `PeriodicBackgroundService` never overlaps cycles, so a project that becomes New, is approved or has its
  specification changed waits for the slowest analysis in another project, however long, and a re-analysis waits for
  every first analysis of the same cycle.

An analysis is a long model call (Wyvern's may take up to `OverseerTurns` turns, and asks for one repair), so a slow or
stuck provider for one project stalls the pipeline before execution for all of them. TASK-290's shape applies: start
each project's analysis and keep it per project, skip a project whose analysis is still going, and have `StopAsync`
wait for the work in flight.

## Acceptance criteria

- [ ] A project ready for Wyrm's pre-analysis starts it within a cycle while another project's pre-analysis is still going
- [ ] The same for Wyvern's analysis, a re-analysis of a changed specification, and a project's verification
- [ ] A project is never analysed twice at once by the same service
- [ ] The per-service concurrency limit (`MaxConcurrentProjects`) still holds
- [ ] Shutdown waits for the analyses in flight
- [ ] Tests with one project's analysis held open, for each service

## Out of scope

- The execution cycle (TASK-290) and areas within a project (TASK-321)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-322` — leave empty until then._
