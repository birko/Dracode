---
id: TASK-377
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-51, SH-62, SH-72]
pr: null
github-issue: null
jira-key: null
---

# With Wyrm switched off, a project is analysed again every minute

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-51 (P1).** With the Wyrm agent disabled, a fully successful analysis is repeated every cycle.
  - Where: `DraCode.KoboldLair/Services/ProjectService.cs AnalyzeProjectAsync (the 'wyrmEnabled && allAreasComplete' branch); DraCode.KoboldLair.Server/Services/WyvernProcessingService.cs:56-80`
  - When: A person disables Wyrm for a project (Keeper's manage_agents, or PATCH /projects/{id}/agents/wyrm) before its first analysis or a re-analysis: a paid full analysis every minute, and the project never leaves WyrmAssigned.
  - Needs: Wyrm disabled for the project (a supported per-project switch; on by default)
  - Fix: Set Analyzed once all areas are complete, whatever the Wyrm flag, and have WyrmProcessingService pass a project with Wyrm off straight to WyrmAssigned.
- **SH-62 (P3).** A person's choice to disable Wyrm, Wyvern and Drake is undone at the next restart.
  - Where: `DraCode.KoboldLair/Services/ProjectService.cs:1805 InitializeProjectConfigurationsAsync, called from Program.cs:1057`
  - When: A person switches off all three agents of a project to stop it (rather than pausing it), and the server restarts: the project works again and spends.
  - Needs: Wyrm, Wyvern and Drake all disabled on one project
  - Fix: Remove the start-up initialisation (creation and import both enable the agents now), or mark a project as configured.
- **SH-72 (P3).** A project's own Wyrm provider and model are ignored by the pre-analysis.
  - Where: `DraCode.KoboldLair/Factories/WyrmFactory.cs:133`
  - When: A project's Wyrm provider or model is set through /wyvern's project provider or full-config command; its pre-analysis still uses the global one.
  - Needs: a per-project agents.wyrm provider or model
  - Fix: In WyrmFactory resolve project.Agents.Wyrm.Provider/Model through GetProviderSettingsByName, as WyvernFactory does; delete Wyvern's unused fields.

## Acceptance criteria

- [x] SH-51 no longer happens
- [x] SH-62 no longer happens
- [x] SH-72 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

- SH-51: an analysis with every area done sets Analyzed whatever the Wyrm switch; `WyrmProcessingService` passes a project
  with Wyrm off to WyrmAssigned without a model call.
- SH-62: `InitializeProjectConfigurationsAsync` is removed; creation and import enable the agents.
- SH-72: `WyrmFactory` resolves the project's provider by name, and its model with or without a provider. Wyvern's unused
  Wyrm settings are deleted.
