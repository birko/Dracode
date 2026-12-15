---
id: TASK-290
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-17]
pr: null
github-issue: null
jira-key: null
---

# One execution cycle waits for every Kobold run of every project, so a slow run delays new work everywhere

## Context

`DrakeExecutionService` (`DraCode.KoboldLair.Server/Services/DrakeExecutionService.cs`, about line 100) awaits
`Task.WhenAll` of the runs it started across all projects, and `PeriodicBackgroundService` (about line 40) never
overlaps cycles. A task that becomes ready in project B therefore waits for the slowest run in project A, however
long. Combined with a hung model call that is never cancelled (TASK-289), one run stalls the whole server.

Whether a model call can hang past its provider timeout was not checked; the delay from a merely long run is
certain.

## Acceptance criteria

- [ ] A ready task of one project starts within a cycle while another project's run is still going
- [ ] The per-project and per-agent parallel limits still hold
- [ ] Shutdown still waits for the runs and saves their plans (TASK-121)
- [ ] A test shows the first criterion with a run held open

## Out of scope

- Distributing work across servers

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-290` — leave empty until then._
