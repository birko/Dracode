---
id: TASK-276
parent: STORY-023
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: in-progress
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

- [x] The workspace and the home page use the window's width on a wide screen (no empty bands beside them); the
      board's columns widen with it.
- [x] Dragon is wider at rest on a wide screen (a share of the width with a sensible minimum and maximum), and a
      width the person dragged is still kept.
- [x] Reading pages (settings, budgets, keys) may stay capped for line length, but centred.
- [x] Nothing changes below 1600 px; phone and tablet layouts unchanged.
- [x] The Playwright smoke still passes; a check at a wide viewport (e.g. 3440×1440) that the workspace fills it.

## Out of scope

- Changing Birko.Web.Shell's default cap for other consumers (DraCode sets its own value; a Birko change only if the
  shell offers no per-page way).
- New layouts for extra panels on wide screens.

## Human test plan

- [x] Chrome full screen on the 3440×1440 monitor: home, a project's Board, Spec and Runs tabs, and Settings. Expected:
      no empty side bands on home and workspace; board cards show their titles; Dragon comfortably wide; settings
      centred.
  - **Failed 2026-12-15:** Dragon at a quarter of the width, at most 640 px, was too narrow for the person; and a
    scrollbar showed beside Dragon's chat (the dock's 1px border overflowed its column by 2px, on every desktop
    width). Both fixed in this task: 30%, at most 1000 px, and `box-sizing: border-box` on the dock.
  - **Passed 2026-12-15:** against a throwaway server (`handoff-users-2`): home 8 cards across, Dragon's column 1000 px;
    the workspace 3398 px wide, board columns 540 px with full card titles; Spec and Runs fill the width; the project
    Settings tab's panels and the Settings page are centred; no scrollbar beside Dragon. A width the person dragged
    (1068 px) was kept.
- [x] The same below 1600 px (a 1280 px window): unchanged from today. Reworded 2026-12-15 at the person's decision: it
      read "1920×1080 and 1280 px", but the acceptance criteria start the wide layout at 1600 px, so a 1920 px window
      takes the full width too, which the person chose over starting it at 2400 px.
  - **Passed 2026-12-15:** a 1280 px window (1264 px of page) has the tablet layout as before, Dragon the overlay
    button, the page in its 1400 px column. At 1920×1080 the page takes the full width (1904 px), as now intended.

## Implementation plan

A wide screen is a window of 1600 px or more (`WIDE_MEDIA` in `services/layout-mode.ts`); below it every rule here is
off, so nothing changes there.

1. `app-shell.ts`: on a wide screen set `--b-content-max-width: none` on the shell, except on reading pages
   (`#/settings…`, `#/profile`, `#/notifications`), which keep Birko's centred 100rem cap. The shell sets a
   `reading-page` attribute from the hash. No Birko change: the shell already reads the variable.
2. `home-view.ts`: on a wide screen Dragon's column is `clamp(360px, 30%, 1000px)` (first 25% and 640px; widened at the person's ask on the wide monitor).
3. `project-workspace.ts`: Dragon's rest width with no width of the person's own is 30% of the split, between 360 and
   1000 px, on a wide screen; still 360 px below it. `b-split-panel` takes only plain lengths (no `clamp()`), so it is
   computed in px and recomputed on a window resize. A dragged width is stored and wins, as now.
4. Settings tab, decision-gate panel, budgets: their capped panels are centred on a wide screen.
5. The board needs nothing: its columns already have no maximum and widen with the tab.
6. Playwright `wide-screen.spec.ts`: at 3440×1440 the workspace and home fill the window (no side bands), Dragon is
   1000 px at rest, a dragged width is kept, a board column is wider than at 1400 px, the settings page stays capped and
   centred; at 1400 px Dragon is still 360 px. Run the whole e2e suite and the human test on the wide monitor.
