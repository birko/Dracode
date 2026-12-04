---
id: TASK-117
parent: STORY-039
feature: null
status: done
priority: P3
assignee: ai
created: 2026-10-07
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Archive the two stale Birko.Web docs (investigation report, shell fixes)

## Context

`docs/Birko.Web.Investigation-Report.md` (dated 2026-04-11) blames a blank screen on wrong esbuild aliases, `render()`
without error handling, a doubly created shell and a page that never mounts it. Only the last is still true (TASK-072): the
aliases are fixed in `build.js` and `BaseComponent` now wraps `render()`. `docs/Birko.Web.Shell-Fixes.md` (1,240 lines)
proposes framework changes that were mostly never made and that the 2026-10-07 review supersedes. Both still read as current.

## Acceptance criteria

- [x] Both files move under an archive folder (or are deleted) with a one-line pointer to EPIC-018 / Birko EPIC-019
- [x] `docs/README.md` and `CLAUDE.md` no longer present them as current

## Out of scope

- Writing new web docs

## Human test plan

N/A — documentation move.

## Implementation plan

Decided with the user 2026-12-04: delete both files rather than archive them. Git history keeps them, and the commit
message and these notes point to what replaced them, so no archive folder is left to look current.

## Notes

- **Done 2026-12-04.** Both files are deleted:
  - `docs/Birko.Web.Investigation-Report.md`
  - `docs/Birko.Web.Shell-Fixes.md`
- **Where their subject lives now:**
  - this repository's EPIC-018 (adopting Birko's upstreams; STORY-039 for Birko.Web);
  - Birko's EPIC-019 (the backports from DraCode);
  - TASK-072 (the shell that never mounted), the one finding still true when this task was filed.
- **Links.** Nothing linked to either file: `docs/README.md`, CLAUDE.md and the code named neither, so no index needed
  changing.
- **Tests.** No code changed.
- **Human test.** N/A, as planned.
