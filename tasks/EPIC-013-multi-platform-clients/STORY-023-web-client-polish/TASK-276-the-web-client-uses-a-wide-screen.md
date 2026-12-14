---
id: TASK-276
parent: STORY-023
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-14
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-056]
pr: null
github-issue: null
jira-key: null
---

# The web client uses a wide screen

## Context

The person reported (2026-12-14) that on a wide monitor at full screen the layout is not shown correctly. Seen in
Chrome on a 3440×1440 screen (window 3440 px wide), against a throwaway server:
- Every page sits in a 1442 px column starting at x = 999: about 1000 px empty on each side. Measured:
  `.app-content-inner` 1442 px wide, `max-width: 1400px`.
- The workspace's split panel is 1400 px; the board (`b-kanban`) 1026 px with five columns about 190 px each, so a
  card's title is cut ("Create check.py that prints python works for…"); Dragon's dock 345 px.
- The home page: the same column, Dragon a fixed 360 px column.

Mechanism: Birko.Web.Shell's `b-core-app-shell` caps `.app-content-inner` at `var(--b-content-max-width, 100rem)`,
centred (`Birko.Web.Shell/src/shell/b-core-app-shell.ts` ~528); DraCode never sets `--b-content-max-width`. The client
has no breakpoint above 1280 px (`services/layout-mode.ts`: phone below 900, tablet 900–1279, desktop from 1280).
Dragon is a fixed 360 px at rest (`project-workspace.ts` ~60, `home-view.ts` ~135). Some settings panels cap at
44–48 rem, left-aligned (`settings-tab.ts`, `decision-gate-panel.ts`, `budgets-tab.ts`).

## Acceptance criteria

- [ ] The workspace and the home page use the window's width on a wide screen (no empty bands beside them); the
      board's columns widen with it.
- [ ] Dragon is wider at rest on a wide screen (a share of the width with a sensible minimum and maximum), and a
      width the person dragged is still kept.
- [ ] Reading pages (settings, budgets, keys) may stay capped for line length, but centred.
- [ ] Nothing changes below 1600 px; phone and tablet layouts unchanged.
- [ ] The Playwright smoke still passes; a check at a wide viewport (e.g. 3440×1440) that the workspace fills it.

## Out of scope

- Changing Birko.Web.Shell's default cap for other consumers (DraCode sets its own value; a Birko change only if the
  shell offers no per-page way).
- New layouts for extra panels on wide screens.

## Human test plan

- [ ] Chrome full screen on the 3440×1440 monitor: home, a project's Board, Spec and Runs tabs, and Settings. Expected:
      no empty side bands on home and workspace; board cards show their titles; Dragon comfortably wide; settings
      centred.
- [ ] The same at 1920×1080 and at 1280 px: unchanged from today.

## Implementation plan

_Populated by `/tasks plan TASK-276` — leave empty until then._
