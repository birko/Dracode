---
id: TASK-344
parent: STORY-062
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P0
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-57, SH-84, SH-114, SH-165, SH-166]
pr: 276
github-issue: null
jira-key: null
---

# Any signed-in user can run /wyvern commands on every project and on the server's settings

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-57.** `DraCode.KoboldLair.Server/Services/CommandHandlers/ProjectConfigCommandHandler.cs:131`.
  get_all_project_configs, get_project_config_full, update_project_config_full, toggle_agent, delete_project_config
  and the rest look a project up by id only. WebSocketCommandHandler passes the caller to cancel_dragon_request alone,
  and the endpoint only requires authorization. A non-owner can change another owner's agents and allowed external
  paths; REST answers 404 for the same project.
- **SH-84.** `DraCode.KoboldLair.Server/Services/WebSocketCommandHandler.cs:49`. With JWT on, /wyvern only has
  RequireAuthorization. The caller is passed only to cancel_dragon_request. get_projects and get_hierarchy return
  ProjectService.GetAllProjects() for everyone, although REST answers 404 for another owner's project.
  configure_provider calls SetProviderForAgent with no manage_config check, and update_project_config* takes any
  project id.
- **SH-114.** `DraCode.KoboldLair.Server/Services/CommandHandlers/ProviderCommandHandler.cs:51`. The /wyvern endpoint
  only has RequireAuthorization (Program.cs), WyrmService and WebSocketCommandHandler.Map check no permission, and
  ConfigureProviderAsync calls SetProviderForAgent directly. A caller with role 'user' sends configure_provider
  {agentType:'dragon', providerName:'x'} and the server-wide assignment changes. Keeper's user_settings tool in
  DragonService.cs line 783 is wired without an admin check too.
- **SH-165.** `DraCode.KoboldLair.Server/Services/CommandHandlers/MetricsCommandHandler.cs:59`. The /wyvern endpoint
  only requires an authenticated caller. GetMetricsAsync reads GetAllProjects() and the server-wide budget status, and
  GetComparisonAsync (line 166) returns any project's tasks by id, with no owner or permission check. A plain 'user'
  role therefore gets data that REST refuses with 404 or 403.
- **SH-166.** `DraCode.KoboldLair.Server/Services/CommandHandlers/StatsCommandHandler.cs:106`. GetProjectsAsync
  returns GetAllProjects() as full Project objects (paths, security settings, owner) to any signed-in caller.
  GetHierarchyAsync (line 30) and GetProjectAgentsAsync (line 115) are unscoped too, whereas the REST stats endpoints
  apply CanAccess / VisibleProjects.

## Acceptance criteria

- [x] Each `/wyvern` command that reads or changes a project answers another owner's project as not found, as REST
      does
- [x] Provider changes need `manage_config`; server-wide figures need `view_all`
- [x] With sign-in off, the local user keeps every command
- [x] Tests: owner, non-owner and admin for each command group

## Out of scope

- Dragon's council tools that are not owner-scoped either (SH-8, SH-28, SH-58 and others): [[TASK-359]]

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-344` — leave empty until then._
