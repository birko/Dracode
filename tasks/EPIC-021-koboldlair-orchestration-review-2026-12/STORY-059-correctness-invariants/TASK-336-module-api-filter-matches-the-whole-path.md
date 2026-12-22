---
id: TASK-336
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [FIELD-061]
pr: 259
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

- [x] The filter matches path segments relative to the workspace (a folder named `node_modules`, `.git`, `bin`, `obj`,
      a test folder or test file by its naming convention), never the workspace's own location or a substring of a name
- [x] `PlanningContextGathererTests` covers a workspace under a folder whose name contains "test", and a file such as
      `contest.ts`

## Out of scope

- Which files count as tests per language beyond the folder and name conventions the fix chooses

## Human test plan

N/A — fully covered by automated tests.
## Outcome

The planner's module APIs no longer disappear because of where the workspace sits.

**The fix.** `PlanningContextGatherer.IsModuleSource` judges a file by its path relative to the workspace. It matches
whole folder and file names, never substrings of the full path.
- **Ignored folders:** the same list as the workspace listing (`FirstPromptBudget.IgnoredDirectories`: `.git`,
  `node_modules`, `bin`, `obj`, `.vs`).
- **Test folders:** `test`, `tests`, `__tests__`, `spec`, `specs`, or a name ending `.Tests` / `.Test`.
- **Test files**, by each language's naming:
  - `*.test.*` and `*.spec.*`;
  - Python `test_*.py` and `*_test.py`;
  - C# `*Tests.cs` and `*Test.cs`, matched case-sensitively, so `Contest.cs` is not a test.
- **Before**, a workspace under `contest-app`, `latest`, `cabinet` or `objects` gave no module APIs at all. Inside a
  workspace, files such as `contest.ts`, `subject.cs` or `robin.py` were skipped too.

**Tests** in `PlanningContextGathererTests`:
- `A_workspace_under_a_folder_whose_name_holds_test_bin_or_obj_still_gives_its_apis`: 4 cases, one per folder name above;
- `A_file_is_module_source_by_its_folder_and_file_names_not_by_letters_in_them`: 17 paths.

**Proof that the tests can fail.** With the old full-path filter put back, 4 of 27 failed: all four folder cases.
With test files detected by substring again, 2 of 27 failed: `src/contest.ts` and `src/Contest.cs`. The path cases
for test folders, test files and ignored folders are contract pins on what was skipped before and still is.
Suite: 1803/1803.

**Judgement call.** Test detection is by naming convention, not by any "test" in a name. The rule is stricter than
before for real tests (named per convention) and looser for anything else. A test file named against every convention
now reaches the planner's API list. That costs at most a few extra lines in a prompt, where the old rule silently
emptied the list.

## Progress log

- step 2 — picked; ranked above TASK-310 because it is the pool's only defect (wrong results, silent: the planner loses every module API with no word why), TASK-310 is a refactor
- step 3 — verified: held (the filter ran on the full path; any workspace path holding "test", "bin" or "obj" dropped every file)
- step 3b — not planned: one file, 2 criteria, no feature:, no unknowns
- step 4 — layer: local
- step 5 — fix in PlanningContextGatherer.cs (IsModuleSource); tests in PlanningContextGathererTests (21 cases); CLAUDE.md; suite 1803/1803
- step 6 — old filter back: 4/27 failed; substring test check: 2/27 failed; fix-dependent = the 4 folder cases, src/contest.ts, src/Contest.cs; contract pins = the excluded-path cases
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
