---
id: TASK-216
parent: STORY-052
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-25
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-211]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Merging a feature updates the project changelog

## Context

FEATURE-078 D12. Merging a feature branch records its changes in the project changelog automatically.

Decisions: FEATURE-078 D12.

## Acceptance criteria

- [x] Merging a feature adds its changes to the project changelog
- [x] The changelog follows the standard format

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] Merge a feature on a throwaway project: the changelog gains its entry

## Implementation plan

Decided by the person (2026-11-28): the entry is the feature and its work, written with no model; it is written after the
merge, on main, and committed when the project's lifecycle-commits setting is on; only a feature's branch, only with the
lifecycle layer on.

1. `ProjectChangelog.Add` (pure): under `## [Unreleased]` (made above the first release when missing; a whole file when
   there is none), the feature under `### Added` as "- **Name**: lead of its description" with sub-bullets: its approved
   and changed decisions when it keeps a ledger, else its done tasks; its done fix tasks under `### Fixed` (the "what"
   of "fail (kind): what"). Subsections in the Keep a Changelog order.
2. `ProjectService.RecordMergeInChangelogAsync(project, branch)`: the feature whose `GitBranch` is the branch, the
   project's tasks from the task store, only while the repository is on main; commits `CHANGELOG.md` alone
   ("docs: changelog for <feature>") when `LifecycleCommits` is on.
3. Both merge paths call it: Sentinel's `git_merge` (an `onMerged` callback through `SentinelAgent`, set in
   `DragonService`, which says so in its reply) and `POST /projects/{id}/git/branches/{name}/merge` (`changelog` in the
   answer, which the Git tab's merge message mentions).

## Notes

- Tests: `ProjectChangelogTests` (format, ledger, part-built, rewrite, long description, missing section),
  `GitEndpointsTests` (merge records and commits; no feature or layer off: no entry), e2e `git.spec.ts`. Full suite 848
  passed; e2e 200 passed.
- Human test (the TASK-214 throwaway server and project, live model): Dragon's Sentinel merged the Ordering branch;
  main got the merge and then "docs: changelog for Ordering", and its reply said the feature was recorded.
- The live run showed two problems, fixed then:
  - the entry quoted the whole long description;
  - with 1 of 10 tasks done, it listed the ledger's decision as if built.
  A long description now keeps its lead, cut at a colon or dash, or at 120 characters. A feature merged before all its
  tasks are done reads "(in part)" and lists only its done tasks. A later merge rewrites the feature's entry in place
  rather than skipping it. Rechecked live: a second merge of the branch through REST rewrote the entry to
  "(in part)" with the three tasks done by then.
- Not in scope: cutting a release section (versions) stays with the person.
