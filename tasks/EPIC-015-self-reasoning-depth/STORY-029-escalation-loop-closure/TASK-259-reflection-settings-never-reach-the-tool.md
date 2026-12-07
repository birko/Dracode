---
id: TASK-259
parent: STORY-029
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-06
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# The `reflect` tool follows `KoboldLair:Reflection`

## Context

Found 2026-12-06 while grilling TASK-026. `Kobold` builds its `ReflectionTool` with `null` for the configuration, on
both plan paths (`Kobold.cs`, both `new ReflectionTool(...)` calls). The tool then uses `new ReflectionConfiguration()`.
So `KoboldLair:Reflection`'s `Enabled`, `EscalationConfidenceThreshold` and `StallDetectionCount` never reach the tool
that escalates. CLAUDE.md documents them as if they did. The monitor's own settings (`MonitorIntervalSeconds`, …) are
read by `ReasoningMonitorService` and are not affected.

## Acceptance criteria

- [ ] The configured `ReflectionConfiguration` reaches every Kobold's `ReflectionTool`, from the server's configuration
      through `KoboldFactory` or Drake
- [ ] A test: a threshold set in configuration changes when `reflect` escalates, and `Enabled: false` raises no escalation
- [ ] CLAUDE.md's Reflection Configuration section matches what is read

## Out of scope

- New reflection settings

## Human test plan

- [ ] None: automated tests cover it

## Implementation plan

_Populated by `/tasks plan TASK-259` — leave empty until then._
