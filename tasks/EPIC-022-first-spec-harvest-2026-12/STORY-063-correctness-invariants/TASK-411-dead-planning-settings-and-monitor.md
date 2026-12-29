---
id: TASK-411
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
findings: [SH-40, SH-64, SH-112]
pr: null
github-issue: null
jira-key: null
---

# Settings and checks that do nothing

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-40 (P3).** Planner settings are never read: Planning:PlannerProvider, PlannerModel, MaxPlanningIterations, SavePlanProgress and ResumeFromPlan have no effect.
  - Where: `DraCode.KoboldLair/Factories/DrakeFactory.cs:285-301; DraCode.KoboldLair/Models/Configuration/KoboldLairConfiguration.cs:144-171`
  - When: An operator sets Planning:PlannerProvider to run planning on another model; planning goes on with the Kobold's provider and nothing says so.
  - Needs: One of the five Planning settings changed from its default
  - Fix: Honour PlannerProvider/PlannerModel in DrakeFactory, and remove (or warn about) the other three, in the docs too.
- **SH-64 (P3).** The block form of go.work is not understood.
  - Where: `DraCode.KoboldLair/Services/ProjectReferenceDiscoverer.cs ParseGoWorkspace`
  - When: Importing a Go workspace whose go.work has a use block naming a module outside the imported folder.
  - Fix: Parse the use ( ... ) block, skipping // comments.
- **SH-112 (P3).** The monitor's stuck-loop check never sees file writes.
  - Where: `DraCode.KoboldLair.Server/Services/ReasoningMonitorService.cs:92`
  - When: A Kobold rewrites one file many times within a step: no stuck-loop alert, only the later 10-minute stall alert.
  - Fix: Count file writes per path from the tool-call hook on the Kobold and have the monitor read that.

## Acceptance criteria

- [ ] SH-40 no longer happens
- [ ] SH-64 no longer happens
- [ ] SH-112 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-411` — leave empty until then._
