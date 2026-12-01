---
id: TASK-224
parent: STORY-054
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-25
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: 110
github-issue: null
jira-key: null
---

# A scheduled CI check opens an issue when a mirrored lifecycle skill changes

## Context

FEATURE-078 D28. KoboldLair mirrors DraCode's lifecycle skills (C:\Source\project-lifecycle-skills). A mapping
file lists which skill files each KoboldLair agent or tool mirrors and the skills version each was last reviewed
against. A scheduled GitHub Actions job compares them with the skills' latest version and opens or updates one issue
listing the changed files and their changes since the last review. Marking an item reviewed moves its version forward.

Decisions: FEATURE-078 D28.

## Acceptance criteria

- [x] A mapping file lists each mirrored skill file, its KoboldLair counterpart and the reviewed version
- [x] A scheduled workflow opens one issue, or updates the open one, when a mapped file changed
- [x] No change, no issue; the workflow can also be run by hand

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] Run the workflow by hand after a change to a mapped skill file: one issue lists it

## Implementation plan

Decided by the person (2026-12-01): the reviewed version is the skills repo's commit SHA (it has one tag, v0.1.0, and
does not tag releases); an item is a whole skill folder; weekly on Mondays and by hand; one issue, labelled
`lifecycle-skills`, closed when a run finds nothing unreviewed.

1. `.github/lifecycle-skills.json`: each mirrored skill folder, its KoboldLair counterpart(s), the DraCode task that
   mirrored it, and the skills commit it was reviewed at. Baseline: the skills' `origin/main` as it stood when that
   task merged (e403762a for all of them, the skills' latest pushed commit, 15 Nov).
2. `.github/scripts/lifecycle_skills.py` (stdlib): `check` lists, per item, the commits on the skills' `main` that
   touched its folder since its reviewed commit (GitHub's commits API with `path` and `since`) and writes the issue
   body; `reviewed <skill|all> [sha]` moves an item forward. A run by hand may treat every item as reviewed at an older
   commit (`pretend_reviewed`), to see the issue without editing the mapping.
3. `.github/workflows/lifecycle-skills.yml`: weekly and `workflow_dispatch`; runs the unit tests, then the check, then
   creates or edits the open issue, or closes it when nothing is unreviewed.

## Notes

- Tests: `.github/scripts/test_lifecycle_skills.py` (render, no change → no issue, reviewed, the mapping's counterparts
  exist). Run locally against GitHub: no change today (`changed=false`); with every item treated as reviewed at the
  skills' last commit before 1 Nov, the body listed review-comments (2 commits), domain (3), feature (21), tasks (45),
  roll-changelog (2), fix-next (8)… each with its counterpart and a compare link.
- The check sees only the skills' pushed `main`; the local skills checkout holds many unpushed commits, which it
  will report once they are pushed.
- Human test, on GitHub after the merge: a run by hand with `pretend_reviewed` = the skills' last commit before 1 Nov
  (25282f61) passed its 4 tests and opened issue #111, listing the changed folders with their counterparts, commits
  and compare links. A normal run then found nothing unreviewed and closed #111 with its comment. The runner warns that
  `actions/checkout@v4` targets Node.js 20, which is deprecated; it still runs.
