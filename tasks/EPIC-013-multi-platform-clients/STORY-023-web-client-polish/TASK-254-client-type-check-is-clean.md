---
id: TASK-254
parent: STORY-023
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

# The web client's type check is clean

## Context

Found 2026-12-06 during TASK-250. `npx tsc --noEmit -p .` in `DraCode.KoboldLair.Client` reports 33 errors, none in
DraCode's own files: all are in Birko.Web's sources, which `build.js` aliases in and `tsc` then checks under DraCode's
`tsconfig`.

- Most are `NodeListOf<…>` / `HTMLCollection` not being iterable (`b-kanban.ts`, `b-form.ts`, `b-select.ts`,
  `b-rating.ts`, `b-modal.ts`, …).
- DraCode's `tsconfig.json` has `"lib": ["ES2020", "DOM"]`; Birko.Web's own has `"ES2022", "DOM", "DOM.Iterable"`.
- One is different: `b-form.ts(655)` "Untyped function calls may not accept type arguments". It may remain after the
  lib fix and need a look of its own.

The esbuild build is unaffected (it does not type-check), so nothing ships broken. But nobody can use `tsc` to check
DraCode's client today: a real error in DraCode's code would be lost among Birko.Web's 33.

## Acceptance criteria

- [ ] `npx tsc --noEmit -p .` in the client reports no errors
- [ ] DraCode's `tsconfig` takes the libs Birko.Web is written for (at least `DOM.Iterable`) rather than Birko.Web's
      sources being changed to suit DraCode; an error that is Birko.Web's own goes to Birko.Web as a request
- [ ] The client's type check runs somewhere it would be noticed (CI's build, or an npm script the Playwright README
      names)

## Out of scope

- Turning on `strict` for DraCode's own sources

## Human test plan

N/A — the type check is the test.

## Implementation plan

_Populated by `/tasks plan TASK-254` — leave empty until then._
