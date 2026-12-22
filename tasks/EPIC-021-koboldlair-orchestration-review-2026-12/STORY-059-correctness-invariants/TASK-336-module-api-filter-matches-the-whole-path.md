---
id: TASK-336
parent: STORY-059
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [FIELD-061]
pr: null
github-issue: null
jira-key: null
---

# The planner's module APIs are dropped for any workspace whose path contains "test", "bin" or "obj"

## Context

Found while moving the code for TASK-334. `PlanningContextGatherer.ExtractModuleApis`, formerly `Kobold.ExtractModuleApis`,
skips `node_modules`, `.git`, build output and tests with substring checks on the file's **full path**:
`!f.Contains("bin") && !f.Contains("obj") && !f.Contains("test", OrdinalIgnoreCase)`.

So the workspace's own location decides it. A project folder such as `my-contest-app` or `latest`, or a projects path
under `C:\tests\…`, contains "test", and every file is skipped. One under `cabinet`, `combine` or `objects` matches
"bin" or "obj". The planner and the Kobold then get no module APIs: `Module APIs (for import verification)` is
missing from the prompt, and nothing says why. Within the workspace it also skips any file whose name merely contains
the letters, such as `contest.ts`, `robin.py` or `subject.cs`, which are not tests or build output.

## Acceptance criteria

- [ ] The filter matches path segments relative to the workspace (a folder named `node_modules`, `.git`, `bin`, `obj`,
      a test folder or test file by its naming convention), never the workspace's own location or a substring of a name
- [ ] `PlanningContextGathererTests` covers a workspace under a folder whose name contains "test", and a file such as
      `contest.ts`

## Out of scope

- Which files count as tests per language beyond the folder and name conventions the fix chooses

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-310 because it is the pool's only defect (wrong results, silent: the planner loses every module API with no word why), TASK-310 is a refactor
